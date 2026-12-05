using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Feed;

// The shared id-page cache: a hit never touches the database, many cold readers cause one page query, a deep page is never
// stored, a down store still answers with a bounded number of page queries, a held lock serves the stale copy.
public class FeedCacheTests
{
    private const string Key = "pf2:p:all:x:0";

    public sealed class MemoryStore : IFeedPageStore
    {
        public ConcurrentDictionary<string, string> Values { get; } = new();
        public bool Down { get; set; }
        public int Reads;

        public Task<string?> GetAsync(string key)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(Down ? null : Values.GetValueOrDefault(key));
        }

        public Task SetAsync(string key, string value, TimeSpan ttl, string staleKey, TimeSpan staleTtl)
        {
            if (Down) return Task.CompletedTask;
            Values[key] = value;
            Values[staleKey] = value;
            return Task.CompletedTask;
        }

        public Task<bool> TryLockAsync(string lockKey, string token, TimeSpan ttl)
            => Task.FromResult(Down || Values.TryAdd(lockKey, token));

        public Task ReleaseAsync(string lockKey, string token)
        {
            if (!Down && Values.TryGetValue(lockKey, out var held) && held == token) Values.TryRemove(lockKey, out _);
            return Task.CompletedTask;
        }
    }

    private static OutingFeedCache Cache(IFeedPageStore store) => new(store, new OutingMetrics(), NullLogger<OutingFeedCache>.Instance);

    private static Func<CancellationToken, Task<FeedIdPage>> Loader(Action count, int delayMs = 50, FeedIdPage? page = null) => async _ =>
    {
        count();
        await Task.Delay(delayMs);
        return page ?? new FeedIdPage([Guid.NewGuid()], null);
    };

    [Fact]
    public async Task A_hit_never_loads()
    {
        var store = new MemoryStore();
        var cached = new FeedIdPage([Guid.NewGuid()], "next");
        store.Values[Key] = cached.Serialize();
        var loads = 0;
        var page = await Cache(store).GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads)), default);
        Assert.Equal(0, loads);
        Assert.Equal(cached.Ids, page.Ids);
        Assert.Equal("next", page.NextCursor);
    }

    [Fact]
    public async Task Fifty_cold_readers_cause_one_page_query()
    {
        var store = new MemoryStore();
        var cache = Cache(store);
        var loads = 0;
        var pages = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => Task.Run(() => cache.GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads), 200), default))));
        Assert.Equal(1, loads);
        Assert.All(pages, p => Assert.Equal(pages[0].Ids, p.Ids));
        Assert.True(store.Values.ContainsKey(Key));
        Assert.True(store.Values.ContainsKey(OutingFeedKeys.Stale(Key)));
        Assert.False(store.Values.ContainsKey(OutingFeedKeys.Lock(Key)));
    }

    [Fact]
    public async Task A_deep_page_is_never_stored()
    {
        var store = new MemoryStore();
        var loads = 0;
        await Cache(store).GetAsync("pf2:p:all:x:deep", cacheable: false, Loader(() => Interlocked.Increment(ref loads)), default);
        Assert.Equal(1, loads);
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task Store_down_and_200_parallel_readers_make_at_most_four_page_queries()
    {
        var store = new MemoryStore { Down = true };
        var cache = Cache(store);
        var loads = 0;
        var running = 0;
        var peak = 0;
        Func<CancellationToken, Task<FeedIdPage>> load = async _ =>
        {
            Interlocked.Increment(ref loads);
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(100);
            Interlocked.Decrement(ref running);
            return new FeedIdPage([Guid.NewGuid()], null);
        };
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => cache.GetAsync($"pf2:p:c{i % 8}:x:0", true, load, default))));
        Assert.InRange(peak, 1, OutingFeedCache.PageQueries);
        Assert.InRange(loads, 1, 200);
    }

    [Fact]
    public async Task Same_key_with_the_store_down_is_still_one_query()
    {
        var store = new MemoryStore { Down = true };
        var cache = Cache(store);
        var loads = 0;
        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => cache.GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads), 300), default))));
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task A_held_lock_serves_the_stale_copy_without_a_query()
    {
        var store = new MemoryStore();
        var stale = new FeedIdPage([Guid.NewGuid()], null);
        store.Values[OutingFeedKeys.Stale(Key)] = stale.Serialize();
        store.Values[OutingFeedKeys.Lock(Key)] = "other-instance";
        var loads = 0;
        var page = await Cache(store).GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads)), default);
        Assert.Equal(0, loads);
        Assert.Equal(stale.Ids, page.Ids);
    }

    [Fact]
    public async Task A_lock_held_by_another_instance_without_stale_polls_then_falls_through()
    {
        var store = new MemoryStore();
        store.Values[OutingFeedKeys.Lock(Key)] = "other-instance";
        var loads = 0;
        var page = await Cache(store).GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads), 1), default);
        Assert.Equal(1, loads);
        Assert.Single(page.Ids);
        Assert.Equal("other-instance", store.Values[OutingFeedKeys.Lock(Key)]);
    }

    [Fact]
    public async Task A_cancelled_reader_does_not_cancel_the_shared_query()
    {
        var store = new MemoryStore();
        var cache = Cache(store);
        var loads = 0;
        using var cts = new CancellationTokenSource(20);
        var first = cache.GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads), 200), cts.Token);
        var second = cache.GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads), 200), default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var page = await second;
        Assert.Single(page.Ids);
        Assert.Equal(1, loads);
    }

    // X1-34: dated searches (never cacheable) own their slots; a shared refill never waits behind them.
    private static async Task<(TaskCompletionSource Gate, List<Task<FeedIdPage>> Held)> HoldUncachedSlots(OutingFeedCache cache)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var held = Enumerable.Range(0, OutingFeedCache.UncachedQueries)
            .Select(i => cache.GetAsync($"pf2:a:s:c{i}:e0:x:dated", cacheable: false, async _ =>
            {
                Interlocked.Increment(ref started);
                await gate.Task;
                return new FeedIdPage([Guid.NewGuid()], null);
            }, default))
            .ToList();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref started) < OutingFeedCache.UncachedQueries && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.Equal(OutingFeedCache.UncachedQueries, Volatile.Read(ref started));
        return (gate, held);
    }

    [Fact]
    public async Task A_shared_refill_is_not_blocked_behind_four_slow_dated_loads()
    {
        var store = new MemoryStore();
        var cache = Cache(store);
        var (gate, held) = await HoldUncachedSlots(cache);

        var loads = 0;
        var refill = cache.GetAsync(Key, true, Loader(() => Interlocked.Increment(ref loads), 1), default);
        var page = await refill.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, loads);
        Assert.Single(page.Ids);
        Assert.True(store.Values.ContainsKey(Key));
        Assert.All(held, t => Assert.False(t.IsCompleted));
        gate.SetResult();
        await Task.WhenAll(held);
    }

    [Fact]
    public async Task A_dated_load_past_the_wait_limit_answers_busy_without_a_query()
    {
        var cache = Cache(new MemoryStore());
        var (gate, held) = await HoldUncachedSlots(cache);

        var loads = 0;
        await Assert.ThrowsAsync<FeedBusyException>(() =>
            cache.GetAsync("pf2:a:s:c9:e0:x:dated", cacheable: false, Loader(() => Interlocked.Increment(ref loads), 1), default));
        Assert.Equal(0, loads);
        gate.SetResult();
        await Task.WhenAll(held);
    }

    [Fact]
    public async Task A_cancelled_dated_waiter_gives_up_its_turn()
    {
        var cache = Cache(new MemoryStore());
        var (gate, held) = await HoldUncachedSlots(cache);

        var cancelledLoads = 0;
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.GetAsync("pf2:a:s:c8:e0:x:dated", cacheable: false, Loader(() => Interlocked.Increment(ref cancelledLoads), 1), cts.Token));

        gate.SetResult();
        await Task.WhenAll(held);
        var nextLoads = 0;
        await cache.GetAsync("pf2:a:s:c8:e0:x:dated", cacheable: false, Loader(() => Interlocked.Increment(ref nextLoads), 1), default);
        Assert.Equal(0, cancelledLoads);
        Assert.Equal(1, nextLoads);
    }

    [Fact]
    public async Task One_cancelled_waiter_of_a_shared_dated_flight_keeps_the_query_for_the_others()
    {
        var cache = Cache(new MemoryStore());
        var loads = 0;
        using var cts = new CancellationTokenSource(20);
        var first = cache.GetAsync("pf2:a:s:c7:e0:x:dated", cacheable: false, Loader(() => Interlocked.Increment(ref loads), 200), cts.Token);
        var second = cache.GetAsync("pf2:a:s:c7:e0:x:dated", cacheable: false, Loader(() => Interlocked.Increment(ref loads), 200), default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var page = await second;
        Assert.Single(page.Ids);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task A_busy_feed_answers_429_with_retry_after()
    {
        var middleware = new RentNearBy.Api.Middleware.LockTimeoutMiddleware(_ => throw new FeedBusyException(),
            NullLogger<RentNearBy.Api.Middleware.LockTimeoutMiddleware>.Instance, new RentNearBy.Infrastructure.Services.EdgeMetrics());
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = "/api/v1/trips/feed";
        http.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(http);

        Assert.Equal(429, http.Response.StatusCode);
        Assert.Equal(RentNearBy.Core.Models.Outings.OutingRateLimits.LockTimeoutRetryAfterSeconds.ToString(), http.Response.Headers.RetryAfter.ToString());
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
