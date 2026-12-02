using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services;

public class RedisRateLimitService : IRateLimitService, IReadLimiter
{
    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisRateLimitService> _logger;

    // SlidingWindowLog in one atomic script: a sorted set of members scored by time (ms). Returns {allowed, remaining, retryMs}.
    // ARGV: now ms, window ms, max, permits, token.
    private static readonly string _acquire = """
        local key = KEYS[1]
        local now = tonumber(ARGV[1])
        local window = tonumber(ARGV[2])
        local max = tonumber(ARGV[3])
        local permits = tonumber(ARGV[4])
        local token = ARGV[5]
        redis.call('ZREMRANGEBYSCORE', key, '-inf', now - window)
        local used = redis.call('ZCARD', key)
        if used + permits <= max then
            for i = 0, permits - 1 do
                redis.call('ZADD', key, now, token .. ':' .. i)
            end
            redis.call('PEXPIRE', key, window)
            return {1, max - used - permits, 0}
        end
        local need = used + permits - max
        local retry = window
        if need <= used then
            local row = redis.call('ZRANGE', key, need - 1, need - 1, 'WITHSCORES')
            retry = tonumber(row[2]) + window - now
        end
        if retry < 1 then retry = 1 end
        local remaining = max - used
        if remaining < 0 then remaining = 0 end
        return {0, remaining, retry}
        """;

    // ARGV: token, permits.
    private static readonly string _release = """
        local n = 0
        for i = 0, tonumber(ARGV[2]) - 1 do
            n = n + redis.call('ZREM', KEYS[1], ARGV[1] .. ':' .. i)
        end
        return n
        """;

    // Fixed window: INCR, EXPIRE on the first hit, in one command. Returns {count, ttl seconds}. ARGV: window seconds.
    private static readonly string _hit = """
        local n = redis.call('INCR', KEYS[1])
        if n == 1 then redis.call('EXPIRE', KEYS[1], tonumber(ARGV[1])) end
        return {n, redis.call('TTL', KEYS[1])}
        """;

    // Sorted-set keys live apart from the old fixed-window string keys, so a leftover counter never hits WRONGTYPE.
    private static RedisKey KeyOf(string key) => new("sw:" + key);

    private static RedisKey WindowKeyOf(string key) => new("fw:" + key);

    private readonly RedisGuarded _guard;
    private readonly LocalRateLimitFallback _fallback;
    private readonly EdgeMetrics? _metrics;
    private long _fallbackLoggedFor = -1;

    public RedisRateLimitService(
        IConnectionMultiplexer redis, ILogger<RedisRateLimitService> logger, RedisGuarded? guard = null,
        LocalRateLimitFallback? fallback = null, EdgeMetrics? metrics = null)
    {
        _redis = redis;
        _logger = logger;
        _guard = guard ?? new RedisGuarded(redis);
        _fallback = fallback ?? new LocalRateLimitFallback();
        _metrics = metrics;
    }

    public async Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
    {
        permits = Math.Max(1, permits);
        if (_guard.IsOpen) return Local(key, maxAttempts, window, permits);
        var token = $"{Guid.NewGuid():N}.{permits}";
        try
        {
            var db = _redis.GetDatabase();
            var result = (RedisResult[]?)await db.ScriptEvaluateAsync(
                _acquire,
                keys: [KeyOf(key)],
                values:
                [
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    (long)window.TotalMilliseconds,
                    maxAttempts,
                    permits,
                    token,
                ]);

            if (result is null) return Local(key, maxAttempts, window, permits);

            var allowed = (long)result[0] == 1;
            var remaining = (int)(long)result[1];
            var retryMs = (long)result[2];
            return allowed
                ? new RateLimitResult(true, remaining, null, token)
                : new RateLimitResult(false, 0, RateLimitRetry.WholeSeconds(retryMs));
        }
        catch (Exception ex) when (RedisGuarded.IsRedisFailure(ex))
        {
            _guard.Report(ex);
            return Local(key, maxAttempts, window, permits);
        }
    }

    public async Task<RateLimitResult> HitAsync(string windowKey, int max, TimeSpan window)
    {
        if (_guard.IsOpen) return Local(windowKey, max, window, 1);
        try
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(window.TotalSeconds));
            var result = (RedisResult[]?)await _redis.GetDatabase().ScriptEvaluateAsync(
                _hit, keys: [WindowKeyOf(windowKey)], values: [seconds]);
            if (result is null) return Local(windowKey, max, window, 1);
            var count = (long)result[0];
            if (count <= max) return new RateLimitResult(true, (int)(max - count), null);
            var ttl = (long)result[1];
            return new RateLimitResult(false, 0, TimeSpan.FromSeconds(ttl > 0 ? ttl : seconds));
        }
        catch (Exception ex) when (RedisGuarded.IsRedisFailure(ex))
        {
            _guard.Report(ex);
            return Local(windowKey, max, window, 1);
        }
    }

    public async Task ReleaseAsync(string key, string token)
    {
        var dot = token.LastIndexOf('.');
        if (dot < 0 || !int.TryParse(token.AsSpan(dot + 1), out var permits) || permits < 1) return;
        if (_guard.IsOpen) return;
        try
        {
            await _redis.GetDatabase().ScriptEvaluateAsync(
                _release, keys: [KeyOf(key)], values: [token, permits]);
        }
        catch (Exception ex) when (RedisGuarded.IsRedisFailure(ex))
        {
            _guard.Report(ex);
        }
    }

    // Redis cannot answer: the per-instance bucket does, so a flood is still refused. Logged once per breaker opening.
    private RateLimitResult Local(string key, int maxAttempts, TimeSpan window, int permits)
    {
        _metrics?.LocalFallbackUsed();
        var opening = _guard.OpenUntilTicks;
        if (Interlocked.Exchange(ref _fallbackLoggedFor, opening) != opening)
            _logger.LogWarning(EdgeLogEvents.LimitFallback, "outings.limits.local_fallback");
        return _fallback.Take(key, maxAttempts, window, permits);
    }
}
