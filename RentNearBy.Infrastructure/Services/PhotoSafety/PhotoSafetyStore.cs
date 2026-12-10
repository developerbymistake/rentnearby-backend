using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.PhotoSafety;

public sealed record PhotoSafetyState(bool Enabled, double Threshold)
{
    public static readonly PhotoSafetyState Default = new(PhotoSafetyRules.DefaultEnabled, PhotoSafetyRules.DefaultThreshold);
}

public interface IPhotoSafetyStore
{
    Task<PhotoSafetyState> GetAsync();
    // After an admin change in this process; other instances see it when their cache expires.
    void Invalidate();
    // One judged photo. Never fails the upload.
    Task CountAsync(bool refused);
}

// Pattern of FaceFlagReader: a SHORT cache, so every instance sees an admin change without a restart. Unlike a feature switch,
// a read error must not switch the check off: the last value read is kept, and before the first read the defaults (on, 0.40).
public class PhotoSafetyStore(IMemoryCache cache, IServiceScopeFactory scopes, ILogger<PhotoSafetyStore> logger,
    TimeProvider? clock = null) : IPhotoSafetyStore
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);
    private const string CacheKey = "photo_safety_setting";

    public const string CountSql = """
        INSERT INTO "PhotoSafetyDays" ("Day", "Checked", "Refused") VALUES (@day, 1, @refused)
        ON CONFLICT ("Day") DO UPDATE SET "Checked" = "PhotoSafetyDays"."Checked" + 1,
            "Refused" = "PhotoSafetyDays"."Refused" + EXCLUDED."Refused"
        """;

    private long _version;
    private volatile PhotoSafetyState _lastKnown = PhotoSafetyState.Default;

    public async Task<PhotoSafetyState> GetAsync()
    {
        if (cache.TryGetValue(CacheKey, out PhotoSafetyState? cached) && cached != null) return cached;
        var version = Interlocked.Read(ref _version);
        PhotoSafetyState state;
        try
        {
            state = await LoadAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogWarning(ex, "photo.safety.setting_read_failed");
            return _lastKnown;
        }
        if (version == Interlocked.Read(ref _version))
        {
            _lastKnown = state;
            cache.Set(CacheKey, state, CacheFor);
        }
        return state;
    }

    protected virtual async Task<PhotoSafetyState> LoadAsync()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = await db.PhotoSafetySettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == PhotoSafetySetting.SingletonId);
        return row is null ? PhotoSafetyState.Default : new PhotoSafetyState(row.Enabled, row.Threshold);
    }

    public void Invalidate()
    {
        Interlocked.Increment(ref _version);
        cache.Remove(CacheKey);
    }

    public async Task CountAsync(bool refused)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var today = IstTime.TodayIst((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            await db.Database.ExecuteSqlRawAsync(CountSql,
                new NpgsqlParameter("day", NpgsqlDbType.Date) { Value = today },
                new NpgsqlParameter("refused", NpgsqlDbType.Integer) { Value = refused ? 1 : 0 });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "photo.safety.count_failed");
        }
    }
}
