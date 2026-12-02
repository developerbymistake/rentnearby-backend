using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Models.Outings;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Outings;

// Coalesces live hints per (trip, scope): the first hint of a 5 s window goes out, the rest of the window are dropped (the app
// refetches with a trailing debounce, so one hint per window is enough). Redis SET NX PX; a Redis error lets the hint through.
public sealed class LiveHintGate(IMemoryCache memory, ILogger<LiveHintGate> logger, IConnectionMultiplexer? redis = null)
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(OutingRateLimits.HintGateMilliseconds);

    public async Task<bool> PassAsync(Guid tripId, string scope)
    {
        var key = OutingRateLimits.HintGateKey(tripId, scope);
        if (redis is null) return PassLocal(key);
        try
        {
            return await redis.GetDatabase().StringSetAsync(key, 1, Window, When.NotExists);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "outing.hint_gate.redis_failed");
            return true;
        }
    }

    private bool PassLocal(string key)
    {
        if (memory.TryGetValue(key, out _)) return false;
        memory.Set(key, true, Window);
        return true;
    }
}
