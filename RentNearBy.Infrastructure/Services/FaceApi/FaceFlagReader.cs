using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.FaceApi;

// FACE_VERIFY_ENABLED and FACE_GATE from the AppFeatureFlags table. Pattern of MapDiscoveryFeatureReader, but a SHORT cache
// (Face:FlagCacheSeconds): the worker is a separate process and must see an admin toggle without a restart. A missing row or a read error = off.
public sealed class FaceFlagReader(IMemoryCache cache, IServiceScopeFactory scopes, IOptions<FaceOptions> options, ILogger<FaceFlagReader> logger, IFaceReadiness? readiness = null) : IFaceFlags
{
    private const string VerifyKey = "face_flag_verify";
    private const string GateKey = "face_flag_gate";
    private long _version;

    public Task<bool> VerifyEnabledAsync() => ReadAsync(VerifyKey, AppFeatureKeys.FaceVerifyEnabled);

    // The gate blocks only while a traveller can really get verified (server set up and the check switched on).
    public async Task<bool> GateEnabledAsync()
        => options.Value.Enabled && readiness?.Missing() is null && await VerifyEnabledAsync() && await ReadAsync(GateKey, AppFeatureKeys.FaceGate);

    public void Invalidate()
    {
        Interlocked.Increment(ref _version);
        cache.Remove(VerifyKey);
        cache.Remove(GateKey);
    }

    private async Task<bool> ReadAsync(string cacheKey, string featureKey)
    {
        if (cache.TryGetValue(cacheKey, out bool cached)) return cached;
        var version = Interlocked.Read(ref _version);
        bool enabled;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            enabled = await db.AppFeatureFlags.AsNoTracking().Where(f => f.FeatureKey == featureKey).Select(f => f.IsEnabled).FirstOrDefaultAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "face.flag.read_failed {Flag}", featureKey);
            return false;
        }
        if (version == Interlocked.Read(ref _version))
            cache.Set(cacheKey, enabled, TimeSpan.FromSeconds(Math.Max(1, options.Value.FlagCacheSeconds)));
        return enabled;
    }
}
