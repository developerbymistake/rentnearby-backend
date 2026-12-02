using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Models.Outings;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Outings;

// One id page of the feed: up to 20 ids in feed order and the signed cursor of the next page (null at the end).
public sealed record FeedIdPage(IReadOnlyList<Guid> Ids, string? NextCursor)
{
    public static readonly FeedIdPage Empty = new([], null);

    // "next|id,id,...": ids in N format; an empty next is the end.
    public string Serialize() => (NextCursor ?? string.Empty) + "|" + string.Join(',', Ids.Select(i => i.ToString("N")));

    public static FeedIdPage? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var bar = value.IndexOf('|');
        if (bar < 0) return null;
        var next = bar == 0 ? null : value[..bar];
        var body = value[(bar + 1)..];
        if (body.Length == 0) return new FeedIdPage([], next);
        var ids = new List<Guid>();
        foreach (var part in body.Split(','))
        {
            if (!Guid.TryParseExact(part, "N", out var id)) return null;
            ids.Add(id);
        }
        return new FeedIdPage(ids, next);
    }
}

// Key family pf:{kind}:{scope}:{who}:{cursor} (kind p | e; scope all | c{cityKey} | n{cityKey}; who x | A | M | F; cursor 0 for
// the first page, else the signed cursor). Bounded: a cursor is signed and only depths 1..5 are stored.
public static class OutingFeedKeys
{
    public const string Prefix = "pf:";
    public const string ScopeAll = "all";

    public static string CityScope(long cityKey) => "c" + cityKey.ToString(CultureInfo.InvariantCulture);

    public static string NearScope(long cityKey) => "n" + cityKey.ToString(CultureInfo.InvariantCulture);

    public static string Page(string kind, string scope, string? who, string? cursor, int limit)
    {
        var k = kind == OutingKinds.Event ? "e" : "p";
        var w = string.IsNullOrEmpty(who) ? "x" : who;
        var c = string.IsNullOrEmpty(cursor) ? "0" : cursor;
        var key = $"{Prefix}{k}:{scope}:{w}:{c}";
        return limit == OutingLimits.PageDefault ? key : key + ":l" + limit.ToString(CultureInfo.InvariantCulture);
    }

    public static string Lock(string key) => key + ":lock";

    public static string Stale(string key) => key + ":stale";
}

// Where id pages live. Every call is best effort: a failure or an open breaker reads as a miss, a write as a no-op, and a
// lock as granted (the per-process single-flight still bounds the database).
public interface IFeedPageStore
{
    Task<string?> GetAsync(string key);

    Task SetAsync(string key, string value, TimeSpan ttl, string staleKey, TimeSpan staleTtl);

    Task<bool> TryLockAsync(string lockKey, string token, TimeSpan ttl);

    Task ReleaseAsync(string lockKey, string token);
}

// The Redis store, every call through the RedisGuarded breaker (OOM = miss).
public sealed class RedisFeedPageStore(RedisGuarded redis) : IFeedPageStore
{
    // Compare-and-delete: a fill slower than the lock TTL never deletes another instance's lock.
    private const string ReleaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
        return 0
        """;

    public Task<string?> GetAsync(string key) => redis.TryAsync<string?>(async db => await db.StringGetAsync(key), null);

    public Task SetAsync(string key, string value, TimeSpan ttl, string staleKey, TimeSpan staleTtl)
        => redis.TryAsync(async db =>
        {
            var batch = db.CreateBatch();
            var fresh = batch.StringSetAsync(key, value, ttl);
            var stale = batch.StringSetAsync(staleKey, value, staleTtl);
            batch.Execute();
            await Task.WhenAll(fresh, stale);
            return true;
        }, false);

    public Task<bool> TryLockAsync(string lockKey, string token, TimeSpan ttl)
        => redis.TryAsync(db => db.StringSetAsync(lockKey, token, ttl, When.NotExists), true);

    public Task ReleaseAsync(string lockKey, string token)
        => redis.TryAsync(async db =>
        {
            await db.ScriptEvaluateAsync(ReleaseScript, [lockKey], [token]);
            return true;
        }, false);
}

// Shared id pages (singleton). Hit = 1 store read. Miss: a per-process single-flight per key (Lazy task), at most PageQueries
// page statements at once in the process, a store lock (SET NX) across instances, losers serve the 60 s stale copy or poll the
// winner; store down = the same single-flight straight to the database. TTL only: no bump calls, no card cache.
public sealed class OutingFeedCache(IFeedPageStore store, OutingMetrics metrics, ILogger<OutingFeedCache> logger)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan StaleTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan LockTtl = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(50);
    public const int PollTimes = 20;
    public const int PageQueries = 4;

    private readonly ConcurrentDictionary<string, Lazy<Task<FeedIdPage>>> _flights = new();
    private readonly SemaphoreSlim _queries = new(PageQueries, PageQueries);

    public bool Warm { get; private set; }

    public async Task<FeedIdPage> GetAsync(string key, bool cacheable, Func<CancellationToken, Task<FeedIdPage>> load, CancellationToken ct)
    {
        if (cacheable && FeedIdPage.Parse(await store.GetAsync(key)) is { } hit)
        {
            metrics.CacheHit();
            return hit;
        }
        metrics.CacheMiss();
        var flightKey = cacheable ? key : key + ":nc";
        var flight = _flights.GetOrAdd(flightKey, k => new Lazy<Task<FeedIdPage>>(() => FillAsync(k, key, cacheable, load)));
        return await flight.Value.WaitAsync(ct);
    }

    // Startup only: fills one page, never throws.
    public async Task WarmAsync(string key, Func<CancellationToken, Task<FeedIdPage>> load, CancellationToken ct)
    {
        try
        {
            var page = await load(ct);
            await store.SetAsync(key, page.Serialize(), Ttl, OutingFeedKeys.Stale(key), StaleTtl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "outings.feed.warm_failed {Key}", key);
        }
    }

    public void MarkWarm() => Warm = true;

    private async Task<FeedIdPage> FillAsync(string flightKey, string key, bool cacheable, Func<CancellationToken, Task<FeedIdPage>> load)
    {
        try
        {
            if (!cacheable) return await QueryAsync(load);
            var token = Guid.NewGuid().ToString("N");
            var locked = await store.TryLockAsync(OutingFeedKeys.Lock(key), token, LockTtl);
            if (!locked)
            {
                if (FeedIdPage.Parse(await store.GetAsync(OutingFeedKeys.Stale(key))) is { } stale) return stale;
                for (var i = 0; i < PollTimes; i++)
                {
                    await Task.Delay(PollEvery);
                    if (FeedIdPage.Parse(await store.GetAsync(key)) is { } won) return won;
                }
            }
            var page = await QueryAsync(load);
            await store.SetAsync(key, page.Serialize(), Ttl, OutingFeedKeys.Stale(key), StaleTtl);
            if (locked) await store.ReleaseAsync(OutingFeedKeys.Lock(key), token);
            return page;
        }
        finally
        {
            _flights.TryRemove(flightKey, out _);
        }
    }

    private async Task<FeedIdPage> QueryAsync(Func<CancellationToken, Task<FeedIdPage>> load)
    {
        await _queries.WaitAsync();
        try
        {
            return await load(CancellationToken.None);
        }
        finally
        {
            _queries.Release();
        }
    }
}

// Warms the feed before the instance takes traffic (hosted services start before the server listens); never blocks start
// for longer than WarmBudget and never fails it.
public sealed class OutingFeedWarmup(IServiceScopeFactory scopes, OutingFeedCache cache, ILogger<OutingFeedWarmup> logger) : IHostedService
{
    public const int TopEventCities = 20;
    public static readonly TimeSpan WarmBudget = TimeSpan.FromSeconds(20);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(WarmBudget);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OutingFeedReader>().WarmAsync(TopEventCities, budget.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "outings.feed.warmup_incomplete");
        }
        cache.MarkWarm();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
