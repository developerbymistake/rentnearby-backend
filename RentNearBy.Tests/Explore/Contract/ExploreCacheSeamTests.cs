using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Explore.Contract;

// The cache seam of the Explore build (Z29), in the ONE feed cache: today's id pages keep 15 s / 60 s, a caller may give its
// own TTLs, and a text payload rides the same single flight, store lock and stale copy. Key helpers are pinned.
public class ExploreCacheSeamTests
{
    // A store that remembers the TTLs of every write.
    private sealed class RecordingStore : IFeedPageStore
    {
        public ConcurrentDictionary<string, string> Values { get; } = new();
        public ConcurrentQueue<(string Key, TimeSpan Ttl, string StaleKey, TimeSpan StaleTtl)> Writes { get; } = new();
        public bool Down { get; set; }

        public Task<string?> GetAsync(string key) => Task.FromResult(Down ? null : Values.GetValueOrDefault(key));

        public Task SetAsync(string key, string value, TimeSpan ttl, string staleKey, TimeSpan staleTtl)
        {
            Writes.Enqueue((key, ttl, staleKey, staleTtl));
            if (Down) return Task.CompletedTask;
            Values[key] = value;
            Values[staleKey] = value;
            return Task.CompletedTask;
        }

        public Task<bool> TryLockAsync(string lockKey, string token, TimeSpan ttl) => Task.FromResult(Down || Values.TryAdd(lockKey, token));

        public Task ReleaseAsync(string lockKey, string token)
        {
            if (!Down && Values.TryGetValue(lockKey, out var held) && held == token) Values.TryRemove(lockKey, out _);
            return Task.CompletedTask;
        }
    }

    private static OutingFeedCache Cache(IFeedPageStore store) => new(store, new OutingMetrics(), NullLogger<OutingFeedCache>.Instance);

    private static readonly FeedIdPage Page = new([Guid.NewGuid(), Guid.NewGuid()], "next");

    private static Func<CancellationToken, Task<FeedIdPage>> PageLoader(Action count, int delayMs = 20) => async _ =>
    {
        count();
        await Task.Delay(delayMs);
        return Page;
    };

    private static Func<CancellationToken, Task<string>> TextLoader(Action count, string value, int delayMs = 20) => async _ =>
    {
        count();
        await Task.Delay(delayMs);
        return value;
    };

    // ------------------------------------------------------------------------------------------------ id pages, the TTLs

    [Fact]
    public void Default_ttls_are_15_and_60_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), OutingFeedCache.Ttl);
        Assert.Equal(TimeSpan.FromSeconds(60), OutingFeedCache.StaleTtl);
        Assert.Equal(TimeSpan.FromSeconds(300), OutingFeedCache.PeoplePoolTtl);
        Assert.Equal(TimeSpan.FromSeconds(900), OutingFeedCache.PeoplePoolStaleTtl);
        Assert.Equal(TimeSpan.FromSeconds(60), OutingFeedCache.NearPoolTtl);
        Assert.Equal(TimeSpan.FromSeconds(180), OutingFeedCache.NearPoolStaleTtl);
        Assert.Equal(TimeSpan.FromSeconds(300), OutingFeedCache.DestinationsTtl);
        Assert.Equal(TimeSpan.FromSeconds(900), OutingFeedCache.DestinationsStaleTtl);
    }

    [Fact]
    public async Task A_call_without_ttls_stores_the_page_for_15_seconds_and_the_stale_copy_for_60()
    {
        var store = new RecordingStore();
        const string key = "pf:p:all:x:0";
        var page = await Cache(store).GetAsync(key, true, PageLoader(() => { }), default);
        Assert.Equal(Page.Ids, page.Ids);
        Assert.Equal("next", page.NextCursor);
        var write = Assert.Single(store.Writes);
        Assert.Equal((key, TimeSpan.FromSeconds(15), key + ":stale", TimeSpan.FromSeconds(60)), write);
        Assert.Equal(Page.Serialize(), store.Values[key]);
        Assert.False(store.Values.ContainsKey(OutingFeedKeys.Lock(key)));
    }

    [Fact]
    public async Task Given_ttls_are_used_for_the_page_and_its_stale_copy()
    {
        var store = new RecordingStore();
        var key = OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleStateScope("Uttarakhand"));
        await Cache(store).GetAsync(key, true, PageLoader(() => { }), default, OutingFeedCache.PeoplePoolTtl, OutingFeedCache.PeoplePoolStaleTtl);
        Assert.Equal((key, TimeSpan.FromSeconds(300), key + ":stale", TimeSpan.FromSeconds(900)), Assert.Single(store.Writes));
    }

    [Fact]
    public async Task Only_one_given_ttl_keeps_the_default_for_the_other()
    {
        var store = new RecordingStore();
        await Cache(store).GetAsync(OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleDistrictScope(Guid.NewGuid())), true, PageLoader(() => { }), default,
            ttl: OutingFeedCache.NearPoolTtl);
        var write = Assert.Single(store.Writes);
        Assert.Equal(TimeSpan.FromSeconds(60), write.Ttl);
        Assert.Equal(OutingFeedCache.StaleTtl, write.StaleTtl);
    }

    [Fact]
    public async Task A_page_that_is_not_cacheable_is_loaded_and_never_stored()
    {
        var store = new RecordingStore();
        var loads = 0;
        var page = await Cache(store).GetAsync("pf:a:s:c1:e0:x:deep", cacheable: false, PageLoader(() => Interlocked.Increment(ref loads)), default,
            TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900));
        Assert.Equal(1, loads);
        Assert.Equal(Page.Ids, page.Ids);
        Assert.Empty(store.Writes);
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task An_empty_id_page_round_trips_and_is_a_hit()
    {
        var store = new RecordingStore();
        var cache = Cache(store);
        var loads = 0;
        Func<CancellationToken, Task<FeedIdPage>> load = _ =>
        {
            Interlocked.Increment(ref loads);
            return Task.FromResult(FeedIdPage.Empty);
        };
        var first = await cache.GetAsync("pf:e:d1:x:0", true, load, default);
        var second = await cache.GetAsync("pf:e:d1:x:0", true, load, default);
        Assert.Empty(first.Ids);
        Assert.Null(first.NextCursor);
        Assert.Empty(second.Ids);
        Assert.Equal(1, loads);
    }

    // ------------------------------------------------------------------------------------------------------ the text twin

    [Fact]
    public async Task Text_hit_never_loads()
    {
        var store = new RecordingStore();
        store.Values[OutingFeedKeys.DestinationsTop] = "[{\"cityKey\":1}]";
        var loads = 0;
        var text = await Cache(store).GetTextAsync(OutingFeedKeys.DestinationsTop, OutingFeedCache.DestinationsTtl, OutingFeedCache.DestinationsStaleTtl,
            TextLoader(() => Interlocked.Increment(ref loads), "[]"), default);
        Assert.Equal("[{\"cityKey\":1}]", text);
        Assert.Equal(0, loads);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task Text_is_stored_with_the_given_ttls_and_a_stale_copy()
    {
        var store = new RecordingStore();
        const string key = OutingFeedKeys.DestinationsTop;
        var text = await Cache(store).GetTextAsync(key, OutingFeedCache.DestinationsTtl, OutingFeedCache.DestinationsStaleTtl,
            TextLoader(() => { }, "[{\"cityKey\":7}]"), default);
        Assert.Equal("[{\"cityKey\":7}]", text);
        Assert.Equal((key, TimeSpan.FromSeconds(300), key + ":stale", TimeSpan.FromSeconds(900)), Assert.Single(store.Writes));
        Assert.Equal("[{\"cityKey\":7}]", store.Values[key]);
        Assert.Equal("[{\"cityKey\":7}]", store.Values[OutingFeedKeys.Stale(key)]);
        Assert.False(store.Values.ContainsKey(OutingFeedKeys.Lock(key)));
    }

    [Fact]
    public async Task Fifty_concurrent_text_readers_of_one_key_cause_one_load()
    {
        var store = new RecordingStore();
        var cache = Cache(store);
        var loads = 0;
        var texts = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => cache.GetTextAsync(
            OutingFeedKeys.DestinationsTop, OutingFeedCache.DestinationsTtl, OutingFeedCache.DestinationsStaleTtl,
            TextLoader(() => Interlocked.Increment(ref loads), "[1]", 200), default))));
        Assert.Equal(1, loads);
        Assert.All(texts, t => Assert.Equal("[1]", t));
        Assert.Single(store.Writes);
    }

    [Fact]
    public async Task One_load_per_key_also_with_the_store_down()
    {
        var store = new RecordingStore { Down = true };
        var cache = Cache(store);
        var loads = 0;
        var texts = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => cache.GetTextAsync(
            "pd:top", TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900), TextLoader(() => Interlocked.Increment(ref loads), "[2]", 200), default))));
        Assert.Equal(1, loads);
        Assert.All(texts, t => Assert.Equal("[2]", t));
    }

    // Another instance holds the store lock: the loser serves the stale copy and runs no load.
    [Fact]
    public async Task A_text_lock_loser_serves_the_stale_copy_without_a_load()
    {
        var store = new RecordingStore();
        const string key = OutingFeedKeys.DestinationsTop;
        store.Values[OutingFeedKeys.Stale(key)] = "[\"stale\"]";
        store.Values[OutingFeedKeys.Lock(key)] = "other-instance";
        var loads = 0;
        var text = await Cache(store).GetTextAsync(key, OutingFeedCache.DestinationsTtl, OutingFeedCache.DestinationsStaleTtl,
            TextLoader(() => Interlocked.Increment(ref loads), "[\"fresh\"]"), default);
        Assert.Equal("[\"stale\"]", text);
        Assert.Equal(0, loads);
        Assert.Empty(store.Writes);
        Assert.Equal("other-instance", store.Values[OutingFeedKeys.Lock(key)]);
    }

    [Fact]
    public async Task A_text_lock_loser_without_a_stale_copy_polls_then_loads_and_leaves_the_foreign_lock()
    {
        var store = new RecordingStore();
        const string key = OutingFeedKeys.DestinationsTop;
        store.Values[OutingFeedKeys.Lock(key)] = "other-instance";
        var loads = 0;
        var text = await Cache(store).GetTextAsync(key, OutingFeedCache.DestinationsTtl, OutingFeedCache.DestinationsStaleTtl,
            TextLoader(() => Interlocked.Increment(ref loads), "[3]", 1), default);
        Assert.Equal("[3]", text);
        Assert.Equal(1, loads);
        Assert.Equal("other-instance", store.Values[OutingFeedKeys.Lock(key)]);
    }

    // An empty text is no payload: it is returned to the caller, never stored, and never served as a hit.
    [Fact]
    public async Task An_empty_text_is_never_stored_and_never_a_hit()
    {
        var store = new RecordingStore();
        var cache = Cache(store);
        var loads = 0;
        var first = await cache.GetTextAsync("pd:top", TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900),
            TextLoader(() => Interlocked.Increment(ref loads), string.Empty, 1), default);
        Assert.Equal(string.Empty, first);
        Assert.Empty(store.Writes);
        Assert.False(store.Values.ContainsKey(OutingFeedKeys.Lock("pd:top")));

        store.Values["pd:top"] = string.Empty;
        var second = await cache.GetTextAsync("pd:top", TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900),
            TextLoader(() => Interlocked.Increment(ref loads), "[4]", 1), default);
        Assert.Equal("[4]", second);
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task A_cancelled_text_reader_does_not_cancel_the_shared_load()
    {
        var store = new RecordingStore();
        var cache = Cache(store);
        using var cts = new CancellationTokenSource();
        var waiting = cache.GetTextAsync("pd:top", TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900), TextLoader(() => { }, "[5]", 300), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var other = await cache.GetTextAsync("pd:top", TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900), TextLoader(() => { }, "[6]", 1), default);
        Assert.Contains(other, new[] { "[5]", "[6]" });
        for (var i = 0; i < 50 && !store.Values.ContainsKey("pd:top"); i++) await Task.Delay(20);
        Assert.True(store.Values.ContainsKey("pd:top"));
    }

    [Fact]
    public async Task A_failed_load_is_not_stored_and_the_next_call_loads_again()
    {
        var store = new RecordingStore();
        var cache = Cache(store);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetTextAsync("pd:top", TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900),
            _ => throw new InvalidOperationException("db"), default));
        Assert.Empty(store.Writes);
        var text = await cache.GetTextAsync("pd:top", TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(900), TextLoader(() => { }, "[7]", 1), default);
        Assert.Equal("[7]", text);
    }

    // ---------------------------------------------------------------------------------------------------------- the keys

    [Fact]
    public void Old_page_keys_are_unchanged()
    {
        Assert.Equal("pf:p:all:x:0", OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.ScopeAll, null, null, OutingLimits.PageDefault));
        Assert.Equal("pf:e:c210000001:F:cur", OutingFeedKeys.Page(OutingKinds.Event, OutingFeedKeys.CityScope(210000001), "F", "cur", OutingLimits.PageDefault));
        Assert.Equal("pf:p:n5:x:0:l10", OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.NearScope(5), null, null, 10));
        Assert.Equal("pf:p:all:x:0:lock", OutingFeedKeys.Lock("pf:p:all:x:0"));
        Assert.Equal("pf:p:all:x:0:stale", OutingFeedKeys.Stale("pf:p:all:x:0"));
    }

    [Fact]
    public void Mixed_keys_carry_kind_a_sort_scope_event_scope_who_and_cursor()
    {
        Assert.Equal("pf:a:s:all:e0:x:0",
            OutingFeedKeys.Mixed(FeedSorts.Start, OutingFeedKeys.ScopeAll, EventScope.None.KeyPart, null, null, OutingLimits.PageDefault));
        Assert.Equal("pf:a:p:all:ea:x:0",
            OutingFeedKeys.Mixed(FeedSorts.Popular, OutingFeedKeys.ScopeAll, EventScope.All.KeyPart, null, null, OutingLimits.PageDefault));
        Assert.Equal("pf:a:s:all:ec210000001:x:cur",
            OutingFeedKeys.Mixed(FeedSorts.Start, OutingFeedKeys.ScopeAll, EventScope.City(210000001).KeyPart, null, "cur", OutingLimits.PageDefault));
        Assert.Equal("pf:a:s:c210000042:ea:F:0",
            OutingFeedKeys.Mixed(FeedSorts.Start, OutingFeedKeys.CityScope(210000042), EventScope.All.KeyPart, JoinGenders.Women, null, OutingLimits.PageDefault));
        Assert.Equal("pf:a:p:all:e0:x:0:l10",
            OutingFeedKeys.Mixed(FeedSorts.Popular, OutingFeedKeys.ScopeAll, EventScope.None.KeyPart, string.Empty, string.Empty, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => OutingFeedKeys.Mixed("title", OutingFeedKeys.ScopeAll, "e0", null, null, 20));
    }

    // A mixed key never collides with a plan or event key, and two event scopes never share a page.
    [Fact]
    public void Mixed_keys_are_their_own_family_and_split_by_event_scope()
    {
        var none = OutingFeedKeys.Mixed(FeedSorts.Start, OutingFeedKeys.ScopeAll, EventScope.None.KeyPart, null, null, 20);
        var city = OutingFeedKeys.Mixed(FeedSorts.Start, OutingFeedKeys.ScopeAll, EventScope.City(1).KeyPart, null, null, 20);
        var all = OutingFeedKeys.Mixed(FeedSorts.Start, OutingFeedKeys.ScopeAll, EventScope.All.KeyPart, null, null, 20);
        Assert.Equal(3, new[] { none, city, all }.Distinct().Count());
        Assert.All(new[] { none, city, all }, k => Assert.StartsWith("pf:a:", k));
        Assert.NotEqual(OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.ScopeAll, null, null, 20), none);
        Assert.NotEqual(all, OutingFeedKeys.Mixed(FeedSorts.Popular, OutingFeedKeys.ScopeAll, EventScope.All.KeyPart, null, null, 20));
    }

    [Fact]
    public void District_scope_and_the_events_page_of_a_district()
    {
        var id = new Guid("fdd36ed4-90b2-547c-a735-ba175ca0e511");
        Assert.Equal("dfdd36ed490b2547ca735ba175ca0e511", OutingFeedKeys.DistrictScope(id));
        Assert.Equal("pf:e:dfdd36ed490b2547ca735ba175ca0e511:x:0",
            OutingFeedKeys.Page(OutingKinds.Event, OutingFeedKeys.DistrictScope(id), null, null, OutingLimits.PageDefault));
    }

    [Fact]
    public void People_pool_and_destination_keys()
    {
        var id = new Guid("fdd36ed4-90b2-547c-a735-ba175ca0e511");
        Assert.Equal("pp:all", OutingFeedKeys.PeoplePoolAll);
        Assert.Equal("pp:all", OutingFeedKeys.PeoplePool("all"));
        Assert.Equal("pp:s:uttarakhand", OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleStateScope("Uttarakhand")));
        Assert.Equal("pp:s:himachal_pradesh", OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleStateScope(" Himachal  Pradesh ")));
        Assert.Equal("pp:d:fdd36ed490b2547ca735ba175ca0e511", OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleDistrictScope(id)));
        Assert.Equal("pd:top", OutingFeedKeys.DestinationsTop);
        Assert.Equal("pp:", OutingFeedKeys.PeoplePrefix);
    }

    // A state name is user text of a profile: only its folded a-z0-9 form reaches a key.
    [Fact]
    public void A_state_scope_never_carries_raw_text()
    {
        foreach (var raw in new[] { "Uttar Pradesh", "uttar:pradesh", "UTTAR\nPRADESH", "Uttar*Pradesh ", "uttar pradesh" })
            Assert.Equal("s:uttar_pradesh", OutingFeedKeys.PeopleStateScope(raw));
        Assert.Matches("^s:[a-z0-9_]*$", OutingFeedKeys.PeopleStateScope("Jammu & Kashmir: क"));
        Assert.Equal("s:jammu_kashmir", OutingFeedKeys.PeopleStateScope("Jammu & Kashmir"));
    }
}
