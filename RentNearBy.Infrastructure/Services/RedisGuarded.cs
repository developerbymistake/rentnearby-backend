using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services;

// The one door to Redis for caches and limit plumbing. No Redis, an open breaker, a Redis error or an out-of-memory
// answer all give the caller its fallback (a miss); the breaker opens for 30 s on a connection or timeout error and
// logs event 7203 once per opening. An OOM answer (maxmemory-policy noeviction) is a miss and never opens the breaker.
public sealed class RedisGuarded(
    IConnectionMultiplexer? redis = null, TimeProvider? clock = null, ILogger<RedisGuarded>? logger = null, EdgeMetrics? metrics = null)
{
    public static readonly TimeSpan BreakerOpenFor = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private long _openUntilTicks;

    public bool Configured => redis is not null;

    public bool IsOpen => _clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _openUntilTicks);

    public bool Available => redis is not null && !IsOpen;

    // Ticks of the current opening; a caller that logs once per opening compares against it.
    public long OpenUntilTicks => Interlocked.Read(ref _openUntilTicks);

    public async Task<T> TryAsync<T>(Func<IDatabase, Task<T>> call, T fallback)
    {
        if (!Available) return fallback;
        try
        {
            return await call(redis!.GetDatabase());
        }
        catch (Exception ex) when (IsRedisFailure(ex))
        {
            Report(ex);
            return fallback;
        }
    }

    // True when the call ran and Redis answered; false = the fallback path was taken.
    public async Task<(bool Ran, T Value)> TryRunAsync<T>(Func<IDatabase, Task<T>> call, T fallback)
    {
        if (!Available) return (false, fallback);
        try
        {
            return (true, await call(redis!.GetDatabase()));
        }
        catch (Exception ex) when (IsRedisFailure(ex))
        {
            Report(ex);
            return (false, fallback);
        }
    }

    public void Report(Exception ex)
    {
        if (IsOutOfMemory(ex))
        {
            metrics?.RedisOom();
            return;
        }
        var now = _clock.GetUtcNow();
        var until = now.Add(BreakerOpenFor).UtcTicks;
        var seen = Interlocked.Read(ref _openUntilTicks);
        if (seen > now.UtcTicks) return;
        if (Interlocked.CompareExchange(ref _openUntilTicks, until, seen) != seen) return;
        metrics?.BreakerOpened();
        // The error type only: a Redis client message can carry the key it was working on.
        _logger.LogWarning(EdgeLogEvents.BreakerOpen, "outings.cache.breaker_open {Seconds} {Error}", (int)BreakerOpenFor.TotalSeconds, ex.GetType().Name);
    }

    public static bool IsOutOfMemory(Exception ex)
        => ex is RedisServerException server && server.Message.StartsWith("OOM", StringComparison.OrdinalIgnoreCase);

    public static bool IsRedisFailure(Exception ex)
        => ex is RedisException or TimeoutException or ObjectDisposedException or System.Net.Sockets.SocketException or IOException;
}
