using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;
using StackExchange.Redis;

namespace RentNearBy.Tests.Social.ProfileViews;

// The drain on an empty queue: LPOP with a count answers nil (null in StackExchange.Redis) when the queue key does not
// exist, which threw a NullReferenceException and logged "profileview.drain tick failed" every 30 s. Null and empty are 0.
public class ProfileViewDrainTests
{
    private static readonly Guid A = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public async Task Missing_queue_key_null_pop_returns_empty_batch()
    {
        var redis = new QueueRedis { NullWhenEmpty = true };
        var batch = await ProfileViewDrainJob.PopBatchAsync(new RedisGuarded(redis.Connection));
        Assert.Empty(batch);
        Assert.Equal(1, redis.Pops);
    }

    [Fact]
    public async Task Empty_queue_drain_returns_zero_and_logs_nothing()
    {
        foreach (var nullWhenEmpty in new[] { true, false })
        {
            var redis = new QueueRedis { NullWhenEmpty = nullWhenEmpty };
            var logger = new ListLogger();
            var job = Job(redis, logger);
            Assert.Equal(0, await job.DrainOnceAsync(CancellationToken.None));
            Assert.Empty(logger.Entries);
        }
    }

    [Fact]
    public async Task Redis_absent_drain_returns_zero_and_logs_nothing()
    {
        var logger = new ListLogger();
        var job = new ProfileViewDrainJob(Scopes(), null!, new RedisGuarded(), TimeProvider.System, logger);
        Assert.Equal(0, await job.DrainOnceAsync(CancellationToken.None));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Non_empty_batch_is_popped_and_drained()
    {
        var day = new DateOnly(2026, 12, 3);
        var at = new DateTime(2026, 12, 3, 5, 0, 0, DateTimeKind.Utc);
        var redis = new QueueRedis { NullWhenEmpty = true };
        redis.Queue.Add(ProfileViewKeys.Item(A, B, day, at));
        redis.Queue.Add(ProfileViewKeys.Item(B, A, day, at));

        var batch = await ProfileViewDrainJob.PopBatchAsync(new RedisGuarded(redis.Connection));
        Assert.Equal(2, batch.Length);
        Assert.Empty(redis.Queue);
        Assert.Equal(2, ProfileViewDrainJob.Parse(batch).Count);
    }

    [Fact]
    public async Task Non_empty_batch_reaches_the_write_and_is_put_back_when_it_fails()
    {
        var day = new DateOnly(2026, 12, 3);
        var at = new DateTime(2026, 12, 3, 5, 0, 0, DateTimeKind.Utc);
        var redis = new QueueRedis { NullWhenEmpty = true };
        redis.Queue.Add(ProfileViewKeys.Item(A, B, day, at));
        var logger = new ListLogger();

        // The scope holds no database: the write throws, so the batch goes back and only a warning is logged.
        Assert.Equal(0, await Job(redis, logger).DrainOnceAsync(CancellationToken.None));
        Assert.Single(redis.Queue);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("profileview.drain_failed", entry.Message);
    }

    [Fact]
    public async Task Junk_only_batch_drains_to_zero_without_a_write()
    {
        var redis = new QueueRedis { NullWhenEmpty = true };
        redis.Queue.Add("junk");
        var logger = new ListLogger();
        Assert.Equal(0, await Job(redis, logger).DrainOnceAsync(CancellationToken.None));
        Assert.Empty(redis.Queue);
        Assert.Empty(logger.Entries);
    }

    private static ProfileViewDrainJob Job(QueueRedis redis, ILogger<ProfileViewDrainJob> logger)
        => new(Scopes(), null!, new RedisGuarded(redis.Connection), TimeProvider.System, logger);

    private static IServiceScopeFactory Scopes()
        => new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private sealed class ListLogger : ILogger<ProfileViewDrainJob>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}

// One Redis list for the drain: LPOP with a count (null on a missing key like the real client, or an empty array) and RPUSH.
public sealed class QueueRedis
{
    public List<RedisValue> Queue { get; } = [];
    public bool NullWhenEmpty { get; set; }
    public int Pops { get; set; }
    public IConnectionMultiplexer Connection { get; }
    internal IDatabase Database { get; }

    public QueueRedis()
    {
        var db = DispatchProxy.Create<IDatabase, QueueRedisProxy>();
        ((QueueRedisProxy)(object)db).Owner = this;
        Database = db;
        var mux = DispatchProxy.Create<IConnectionMultiplexer, QueueRedisProxy>();
        ((QueueRedisProxy)(object)mux).Owner = this;
        Connection = mux;
    }
}

public class QueueRedisProxy : DispatchProxy
{
    internal QueueRedis Owner = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        if (name == "GetDatabase") return Owner.Database;
        lock (Owner)
        {
            switch (name)
            {
                case "ListLeftPopAsync" when args!.Length == 3 && args[1] is long count:
                    Owner.Pops++;
                    if (Owner.Queue.Count == 0) return Task.FromResult<RedisValue[]>(Owner.NullWhenEmpty ? null! : []);
                    var take = (int)Math.Min(count, Owner.Queue.Count);
                    var popped = Owner.Queue.Take(take).ToArray();
                    Owner.Queue.RemoveRange(0, take);
                    return Task.FromResult(popped);

                case "ListRightPushAsync" when args![1] is RedisValue[] values:
                    Owner.Queue.AddRange(values);
                    return Task.FromResult((long)Owner.Queue.Count);
            }
        }
        throw new NotSupportedException($"QueueRedis does not support {name}");
    }
}
