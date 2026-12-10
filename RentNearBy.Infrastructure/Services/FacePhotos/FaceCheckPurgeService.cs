using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

// Hourly: attempts that waited 7 days for an admin become Retake and lose their frames, location and embedding (the user is back to None).
// Daily after 05:00 IST: the tiny rows of rejected, retaken and failed attempts go after 180 days.
public class FaceCheckPurgeService(IServiceScopeFactory scopes, ILogger<FaceCheckPurgeService> logger) : BackgroundService
{
    public const int RetentionDays = 180;
    public const int BatchSize = 500;
    public const int MaxBatchesPerRun = 20;
    public const int PurgeHourIst = 5;
    public static readonly TimeSpan Tick = TimeSpan.FromHours(1);
    public static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);

    private DateOnly? _lastPurgeDay;

    internal static bool PurgeDue(DateTime nowUtc, DateOnly? lastPurgeDay)
        => IstTime.TimeOfDayIst(nowUtc).TotalHours >= PurgeHourIst && lastPurgeDay != IstTime.TodayIst(nowUtc);

    internal static DateTime Cutoff(DateTime nowUtc) => nowUtc.AddDays(-RetentionDays);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            using var timer = new PeriodicTimer(Tick);
            do
            {
                await ExpireAsync(stoppingToken);
                var now = DateTime.UtcNow;
                if (PurgeDue(now, _lastPurgeDay) && await PurgeAsync(now, stoppingToken)) _lastPurgeDay = IstTime.TodayIst(now);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task<int> ExpireAsync(CancellationToken ct)
    {
        var total = 0;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            for (var batch = 0; batch < MaxBatchesPerRun; batch++)
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var expired = await db.Database.SqlQueryRaw<ExpiredRow>(FaceCheckSql.ExpireAwaitingSql,
                    new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = BatchSize }).ToListAsync(ct);
                if (expired.Count > 0)
                    await InboxPush.WriteOnceAsync(db, expired.Select(r => FaceNoticeCopy.Retake(r.UserId, r.CheckId)).ToList(), ct);
                await tx.CommitAsync(ct);
                total += expired.Count;
                if (expired.Count < BatchSize) break;
            }
            if (total > 0) logger.LogInformation("face.expired {Count}", total);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "FaceCheckPurgeService expiry failed");
        }
        return total;
    }

    public sealed class ExpiredRow
    {
        public Guid UserId { get; set; }
        public Guid CheckId { get; set; }
    }

    internal async Task<bool> PurgeAsync(DateTime nowUtc, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var purged = 0;
            for (var batch = 0; batch < MaxBatchesPerRun; batch++)
            {
                var n = await db.Database.ExecuteSqlRawAsync(FaceCheckSql.PurgeTinyRowsSql,
                    [new NpgsqlParameter("cutoff", NpgsqlDbType.TimestampTz) { Value = Cutoff(nowUtc) },
                     new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = BatchSize }], ct);
                purged += n;
                if (n < BatchSize) break;
            }
            logger.LogInformation("face.purged {Count}", purged);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "FaceCheckPurgeService purge failed");
            return false;
        }
    }
}
