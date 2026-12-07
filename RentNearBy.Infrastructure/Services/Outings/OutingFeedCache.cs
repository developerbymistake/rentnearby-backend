using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Utils;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Outings;

// The sort key of one id of a feed page: SortAt in ticks and, on the most-members list only, the member count.
public readonly record struct FeedSortKey(long Ticks, int Members);

// One id page of the feed: up to 20 ids in feed order and the signed cursor of the next page (null at the end).
public sealed record FeedIdPage(IReadOnlyList<Guid> Ids, string? NextCursor)
{
    public static readonly FeedIdPage Empty = new([], null);

    public IReadOnlyList<FeedSortKey>? Keys { get; init; }

    // "next|id,id,...": ids in N format; an empty next is the end. A keyed page writes id:ticks:members per id.
    public string Serialize() => (NextCursor ?? string.Empty) + "|" + string.Join(',', Ids.Select(Part));

    private string Part(Guid id, int i)
        => Keys is { } keys
            ? string.Create(CultureInfo.InvariantCulture, $"{id:N}:{keys[i].Ticks}:{keys[i].Members}")
            : id.ToString("N");

    public static FeedIdPage? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var bar = value.IndexOf('|');
        if (bar < 0) return null;
        var next = bar == 0 ? null : value[..bar];
        var body = value[(bar + 1)..];
        if (body.Length == 0) return new FeedIdPage([], next);
        var ids = new List<Guid>();
        List<FeedSortKey>? keys = null;
        foreach (var part in body.Split(','))
        {
            var fields = part.Split(':');
            if (fields.Length is not (1 or 3) || !Guid.TryParseExact(fields[0], "N", out var id)) return null;
            if (fields.Length == 3)
            {
                if (!long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                    || !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var members)) return null;
                (keys ??= []).Add(new FeedSortKey(ticks, members));
            }
            ids.Add(id);
            if (keys is not null && keys.Count != ids.Count) return null;
        }
        return new FeedIdPage(ids, next) { Keys = keys };
    }
}

// The joined destination list kept in process by DestinationCounts: valid while the shared counts text and the catalog
// version are the same and it is younger than its reader's age limit.
public sealed record DestinationMemo(string Counts, string CatalogVersion, long BuiltAtMs, IReadOnlyList<DestinationDto> Items);

// Key family pf2:{kind}:{scope}:{who}:{cursor} (kind p | e | r; scope all | c{cityKey} | n{cityKey}[:d{districtId}] | r{cityKey} |
// d{districtId} | latest:{eventScope}; who x | A | M | F; cursor 0 for the first page, else the signed cursor). Bounded: a
// cursor is signed and only depths 1..5 are stored. Mixed pages: pf2:a:{sort}:{scope}:{eventScope}:{who}:{cursor}; with scope all
// (Trending, Upcoming) the eventScope part is the constant p (no events: Trending plans only, Upcoming plans and rides).
// People pools pp:*, destination counts pd:top.
public static class OutingFeedKeys
{
    // Shared pages hold public rows only; a viewer's own, friends' or invited rows never enter the cache.
    public const string Prefix = "pf2:";
    public const string ScopeAll = "all";
    // Events only, newest created first (pf2:e:latest:ea:x:0).
    public const string ScopeLatest = "latest";
    public const string PeoplePrefix = "pp:";
    public const string PeoplePoolAll = PeoplePrefix + "all";
    public const string DestinationsTop = "pd:top";

    public static string CityScope(long cityKey) => "c" + cityKey.ToString(CultureInfo.InvariantCulture);

    public static string NearScope(long cityKey) => "n" + cityKey.ToString(CultureInfo.InvariantCulture);

    public static string DistrictScope(Guid districtId) => "d" + districtId.ToString("N");

    public static string LatestScope(string eventScope) => ScopeLatest + ":" + eventScope;

    // "Near <City>": the other catalog cities around one city.
    public static string AroundScope(long cityKey) => "r" + cityKey.ToString(CultureInfo.InvariantCulture);

    // The cursor scope of the most-members list (KeysetCursor.SignList), the same for the parser and the page loader.
    public static string PopularList(string? who) => "popular:" + (string.IsNullOrEmpty(who) ? "x" : who);

    // sort = FeedSorts.Start | Popular; scope = ScopeAll (eventScope p, plans only) | CityScope (eventScope = EventScope.KeyPart e0 | ed{district} | ea).
    public static string Mixed(string sort, string scope, string eventScope, string? who, string? cursor, int limit)
    {
        var w = string.IsNullOrEmpty(who) ? "x" : who;
        var c = string.IsNullOrEmpty(cursor) ? "0" : cursor;
        var key = $"{Prefix}a:{FeedSorts.Letter(sort)}:{scope}:{eventScope}:{w}:{c}";
        return limit == OutingLimits.PageDefault ? key : key + ":l" + limit.ToString(CultureInfo.InvariantCulture);
    }

    // scope = PeopleStateScope (pp:s:{state}); the all-India pool is PeoplePoolAll.
    public static string PeoplePool(string scope) => PeoplePrefix + scope;

    // The state name folded to a-z0-9 words (SearchKeys.Fold): user text never reaches a key as typed.
    public static string PeopleStateScope(string stateName) => "s:" + SearchKeys.Fold(stateName).Replace(' ', '_');

    public static string Page(string kind, string scope, string? who, string? cursor, int limit)
    {
        var k = kind switch { OutingKinds.Event => "e", OutingKinds.Ride => "r", _ => "p" };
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

// A non-cacheable page (dated search, deep page) found every one of its own slots busy for UncachedWait: answered 429.
public sealed class FeedBusyException() : Exception("Feed page slots busy.");

// Shared id pages (singleton). Hit = 1 store read. Miss: a per-process single-flight per key (Lazy task), at most PageQueries
// shared page statements at once in the process, a store lock (SET NX) across instances, losers serve the 60 s stale copy or poll
// the winner; store down = the same single-flight straight to the database. Non-cacheable pages (dated searches, deep pages:
// user-controlled key space) run on their own UncachedQueries slots with a wait limit, so they never queue the shared refills
// of the rails, district events and people pools; a flight whose every waiter left gives up its turn. TTL only: no bump calls.
public sealed class OutingFeedCache(IFeedPageStore store, OutingMetrics metrics, ILogger<OutingFeedCache> logger)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan StaleTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan LockTtl = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(50);
    public const int PollTimes = 20;
    public const int PageQueries = 4;
    public const int UncachedQueries = 4;
    public static readonly TimeSpan UncachedWait = TimeSpan.FromSeconds(2);

    // Slow-moving shared lists: people pools of a state / everywhere, the ranked list of a district (in process), destination counts.
    public static readonly TimeSpan PeoplePoolTtl = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan PeoplePoolStaleTtl = TimeSpan.FromSeconds(900);
    public static readonly TimeSpan NearPoolTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DestinationsTtl = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan DestinationsStaleTtl = TimeSpan.FromSeconds(900);

    // One flight map for both payloads: a key is an id page or a text for its whole life, never both.
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _flights = new();
    private readonly SemaphoreSlim _queries = new(PageQueries, PageQueries);
    private readonly ConcurrentDictionary<string, UncachedFlight> _uncached = new();
    private readonly SemaphoreSlim _uncachedQueries = new(UncachedQueries, UncachedQueries);

    public bool Warm { get; private set; }

    private volatile DestinationMemo? _destinationMemo;

    // Held here because this cache is the process-wide singleton; DestinationCounts lives per request.
    public DestinationMemo? DestinationMemo
    {
        get => _destinationMemo;
        set => _destinationMemo = value;
    }

    // ttl / staleTtl omitted = Ttl / StaleTtl.
    public async Task<FeedIdPage> GetAsync(
        string key, bool cacheable, Func<CancellationToken, Task<FeedIdPage>> load, CancellationToken ct, TimeSpan? ttl = null, TimeSpan? staleTtl = null)
    {
        var text = await GetCoreAsync(key, cacheable, async c => (await load(c)).Serialize(), v => FeedIdPage.Parse(v) is not null,
            ttl ?? Ttl, staleTtl ?? StaleTtl, ct);
        return FeedIdPage.Parse(text) ?? FeedIdPage.Empty;
    }

    // The text twin: any small shared payload (JSON), on the same single flight, store lock and stale copy. An empty text is
    // never stored and never served from the store (it reads as a miss), so load must answer a non-empty text.
    public Task<string> GetTextAsync(string key, TimeSpan ttl, TimeSpan staleTtl, Func<CancellationToken, Task<string>> load, CancellationToken ct)
        => GetCoreAsync(key, cacheable: true, load, v => v.Length > 0, ttl, staleTtl, ct);

    private async Task<string> GetCoreAsync(
        string key, bool cacheable, Func<CancellationToken, Task<string>> load, Func<string, bool> valid, TimeSpan ttl, TimeSpan staleTtl,
        CancellationToken ct)
    {
        if (cacheable && await store.GetAsync(key) is { } hit && valid(hit))
        {
            metrics.CacheHit();
            return hit;
        }
        metrics.CacheMiss();
        if (!cacheable) return await UncachedAsync(key, load, ct);
        var flight = _flights.GetOrAdd(key, k => new Lazy<Task<string>>(() => FillAsync(k, load, valid, ttl, staleTtl)));
        return await flight.Value.WaitAsync(ct);
    }

    // Same key = one statement; the flight is cancelled (slot wait given up) once its last waiter has left.
    private async Task<string> UncachedAsync(string key, Func<CancellationToken, Task<string>> load, CancellationToken ct)
    {
        while (true)
        {
            var flight = _uncached.GetOrAdd(key, static (_, l) => new UncachedFlight(l), load);
            var task = flight.Join(f => RunUncachedAsync(key, f));
            if (task is null)
            {
                _uncached.TryRemove(KeyValuePair.Create(key, flight));
                continue;
            }
            try
            {
                return await task.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                flight.Leave();
                throw;
            }
        }
    }

    private async Task<string> RunUncachedAsync(string key, UncachedFlight flight)
    {
        await Task.Yield();
        try
        {
            if (!await _uncachedQueries.WaitAsync(UncachedWait, flight.Token))
            {
                logger.LogWarning("outings.feed.uncached_busy");
                throw new FeedBusyException();
            }
            try
            {
                // A slot can be handed over after the cancel and before the waiter left the queue: never query for nobody.
                flight.Token.ThrowIfCancellationRequested();
                return await flight.Load(flight.Token);
            }
            finally
            {
                _uncachedQueries.Release();
            }
        }
        finally
        {
            _uncached.TryRemove(KeyValuePair.Create(key, flight));
        }
    }

    private sealed class UncachedFlight(Func<CancellationToken, Task<string>> load)
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly object _gate = new();
        private int _waiters;
        private bool _abandoned;
        private Task<string>? _task;

        public Func<CancellationToken, Task<string>> Load => load;

        public CancellationToken Token => _cts.Token;

        // null = abandoned by its last waiter: the caller starts a fresh flight.
        public Task<string>? Join(Func<UncachedFlight, Task<string>> start)
        {
            lock (_gate)
            {
                if (_abandoned) return null;
                _waiters++;
                return _task ??= start(this);
            }
        }

        public void Leave()
        {
            lock (_gate)
            {
                if (--_waiters > 0 || _task is null || _task.IsCompleted) return;
                _abandoned = true;
            }
            _cts.Cancel();
        }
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

    private async Task<string> FillAsync(
        string key, Func<CancellationToken, Task<string>> load, Func<string, bool> valid, TimeSpan ttl, TimeSpan staleTtl)
    {
        try
        {
            var token = Guid.NewGuid().ToString("N");
            var locked = await store.TryLockAsync(OutingFeedKeys.Lock(key), token, LockTtl);
            if (!locked)
            {
                if (await store.GetAsync(OutingFeedKeys.Stale(key)) is { } stale && valid(stale)) return stale;
                for (var i = 0; i < PollTimes; i++)
                {
                    await Task.Delay(PollEvery);
                    if (await store.GetAsync(key) is { } won && valid(won)) return won;
                }
            }
            try
            {
                var value = await QueryAsync(load);
                if (valid(value)) await store.SetAsync(key, value, ttl, OutingFeedKeys.Stale(key), staleTtl);
                return value;
            }
            finally
            {
                if (locked) await store.ReleaseAsync(OutingFeedKeys.Lock(key), token);
            }
        }
        finally
        {
            _flights.TryRemove(key, out _);
        }
    }

    private async Task<string> QueryAsync(Func<CancellationToken, Task<string>> load)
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
