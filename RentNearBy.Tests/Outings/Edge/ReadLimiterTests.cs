using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Outings.Edge;

// R-M7: a read costs ONE Redis command on ONE fixed-window key with a 60 s life.
public class ReadLimiterTests
{
    private static RedisRateLimitService Limiter(EdgeRedis redis, RedisGuarded? guard = null, LocalRateLimitFallback? local = null, ILogger<RedisRateLimitService>? log = null)
        => new(redis.Connection, log ?? NullLogger<RedisRateLimitService>.Instance, guard ?? new RedisGuarded(redis.Connection), local);

    [Fact]
    public async Task One_read_is_one_redis_command_on_a_key_with_a_60_second_life()
    {
        var redis = new EdgeRedis();
        var me = Guid.NewGuid();
        var key = OutingRateLimits.ReadWindowKey(me, DateTime.UtcNow);

        var result = await Limiter(redis).HitAsync(key, OutingRateLimits.ReadsPerMinute, TimeSpan.FromMinutes(1));

        Assert.True(result.IsAllowed);
        Assert.Equal(["ScriptEvaluateAsync"], redis.Log);
        Assert.Equal((1L, 60), redis.Counters["fw:" + key]);
    }

    [Fact]
    public async Task The_window_refuses_the_call_after_the_limit_and_says_when_to_come_back()
    {
        var redis = new EdgeRedis();
        var limiter = Limiter(redis);
        const string key = "outing:rd:test:1";
        for (var i = 0; i < 3; i++) Assert.True((await limiter.HitAsync(key, 3, TimeSpan.FromMinutes(1))).IsAllowed);

        var denied = await limiter.HitAsync(key, 3, TimeSpan.FromMinutes(1));

        Assert.False(denied.IsAllowed);
        Assert.Equal(TimeSpan.FromSeconds(60), denied.RetryAfter);
        Assert.Equal(4, redis.Commands);
    }

    [Fact]
    public void The_read_key_is_one_key_per_user_per_minute()
    {
        var me = Guid.NewGuid();
        var t = new DateTime(2026, 12, 2, 10, 15, 5, DateTimeKind.Utc);
        Assert.Equal(OutingRateLimits.ReadWindowKey(me, t), OutingRateLimits.ReadWindowKey(me, t.AddSeconds(54)));
        Assert.NotEqual(OutingRateLimits.ReadWindowKey(me, t), OutingRateLimits.ReadWindowKey(me, t.AddSeconds(55)));
        Assert.NotEqual(OutingRateLimits.ReadWindowKey(me, t), OutingRateLimits.FeedWindowKey(me, t));
        Assert.Equal(120, OutingRateLimits.ReadsPerMinute);
        Assert.Equal(60, OutingRateLimits.FeedReadsPerMinute);
    }

    [Fact]
    public void The_read_wrapper_uses_the_window_counter_and_never_the_sliding_log()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Handlers", "Social", "SocialHttp.cs");
        var read = src[src.IndexOf("public static async Task<IResult> ReadAsync(", StringComparison.Ordinal)..src.IndexOf("public static async Task<IResult> WriteAsync(", StringComparison.Ordinal)];
        Assert.Contains("OutingRateLimits.ReadWindowKey(me, DateTime.UtcNow)", read);
        Assert.Contains("OutingRateLimits.FeedWindowKey(me, DateTime.UtcNow)", read);
        Assert.Contains("GetRequiredService<IReadLimiter>()", read);
        Assert.DoesNotContain("limiter.CheckAsync", read);
        Assert.DoesNotContain("BuddyHttp.ReadLimitAsync", read);
    }
}

// R-S17 / S12: with Redis stopped the limits still refuse a flood (per-instance token bucket) and event 7208 is logged
// once per breaker opening; an out-of-memory answer is a miss and does not open the breaker.
public class RedisDownLimitTests
{
    private sealed class CountingLogger : ILogger<RedisRateLimitService>
    {
        public List<EventId> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Events.Add(eventId);
    }

    [Fact]
    public async Task With_redis_down_a_flood_is_still_refused_by_the_local_bucket()
    {
        var redis = new EdgeRedis();
        redis.Down();
        var clock = new EdgeClock();
        var guard = new RedisGuarded(redis.Connection, clock);
        var log = new CountingLogger();
        var limiter = new RedisRateLimitService(redis.Connection, log, guard, new LocalRateLimitFallback(clock));
        var attempt = OutingRateLimits.Attempt(Guid.NewGuid());

        var allowed = 0;
        for (var i = 0; i < 100; i++)
            if ((await limiter.CheckAsync(attempt.Key, attempt.Max, attempt.Window)).IsAllowed) allowed++;

        Assert.Equal(OutingRateLimits.AttemptsPerMinute, allowed);
        Assert.True(guard.IsOpen);
        Assert.Single(redis.Log);
        Assert.Single(log.Events, e => e.Id == EdgeLogEvents.LimitFallback.Id);
    }

    [Fact]
    public async Task The_read_counter_falls_back_the_same_way()
    {
        var redis = new EdgeRedis();
        redis.Down();
        var clock = new EdgeClock();
        var limiter = new RedisRateLimitService(redis.Connection, NullLogger<RedisRateLimitService>.Instance,
            new RedisGuarded(redis.Connection, clock), new LocalRateLimitFallback(clock));

        var allowed = 0;
        for (var i = 0; i < 300; i++)
            if ((await limiter.HitAsync("outing:rd:u:1", 120, TimeSpan.FromMinutes(1))).IsAllowed) allowed++;

        Assert.Equal(120, allowed);
    }

    [Fact]
    public async Task The_breaker_closes_after_30_seconds_and_redis_answers_again()
    {
        var redis = new EdgeRedis();
        redis.Down();
        var clock = new EdgeClock();
        var guard = new RedisGuarded(redis.Connection, clock);
        var limiter = new RedisRateLimitService(redis.Connection, NullLogger<RedisRateLimitService>.Instance, guard, new LocalRateLimitFallback(clock));
        await limiter.CheckAsync("k", 5, TimeSpan.FromMinutes(1));
        Assert.True(guard.IsOpen);

        redis.Up();
        clock.Advance(RedisGuarded.BreakerOpenFor + TimeSpan.FromSeconds(1));
        var result = await limiter.CheckAsync("k", 5, TimeSpan.FromMinutes(1));

        Assert.False(guard.IsOpen);
        Assert.True(result.IsAllowed);
        Assert.NotNull(result.Token);
    }

    [Fact]
    public async Task An_out_of_memory_answer_is_a_miss_and_keeps_the_breaker_closed()
    {
        var redis = new EdgeRedis();
        redis.OutOfMemory();
        var guard = new RedisGuarded(redis.Connection);

        var value = await guard.TryAsync(r => r.StringGetAsync("pf:any"), StackExchange.Redis.RedisValue.Null);
        var limited = await new RedisRateLimitService(redis.Connection, NullLogger<RedisRateLimitService>.Instance, guard, new LocalRateLimitFallback())
            .CheckAsync("k", 1, TimeSpan.FromMinutes(1));

        Assert.True(value.IsNull);
        Assert.False(guard.IsOpen);
        Assert.True(limited.IsAllowed);
        Assert.Null(limited.Token);
    }

    [Fact]
    public async Task No_redis_at_all_reads_as_a_miss()
    {
        var guard = new RedisGuarded();
        Assert.False(guard.Configured);
        Assert.Equal(7, await guard.TryAsync(_ => Task.FromResult(1), 7));
    }

    [Fact]
    public void The_local_bucket_refills_over_the_window_and_tells_the_wait()
    {
        var clock = new EdgeClock();
        var local = new LocalRateLimitFallback(clock);
        for (var i = 0; i < 30; i++) Assert.True(local.Take("k", 30, TimeSpan.FromMinutes(1)).IsAllowed);

        var denied = local.Take("k", 30, TimeSpan.FromMinutes(1));
        Assert.False(denied.IsAllowed);
        Assert.Equal(TimeSpan.FromSeconds(2), denied.RetryAfter);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(local.Take("k", 30, TimeSpan.FromMinutes(1)).IsAllowed);
        Assert.False(local.Take("k", 30, TimeSpan.FromMinutes(1)).IsAllowed);
    }

    [Fact]
    public void A_bug_inside_the_call_is_not_swallowed_as_a_redis_failure()
    {
        Assert.False(RedisGuarded.IsRedisFailure(new InvalidOperationException("bug")));
        Assert.False(RedisGuarded.IsRedisFailure(new NotSupportedException()));
        Assert.True(RedisGuarded.IsRedisFailure(new StackExchange.Redis.RedisTimeoutException("slow", StackExchange.Redis.CommandStatus.Unknown)));
    }
}
