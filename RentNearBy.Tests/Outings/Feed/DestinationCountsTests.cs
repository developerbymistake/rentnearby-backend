using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

// "N active plans" (EXPLORE_ARCH 4.4, Z6, Z28): the shared list from pd:top joined to the catalog (a city missing there is
// dropped, the catalog down = no list), order activePlans DESC then name; the count is LivePublic PLANS only; OwnAsync counts
// only the caller's LivePublic plans.
public class DestinationCountsTests
{
    private static TripCityInfo City(long key, string name, string state = "Uttarakhand")
        => new() { CityKey = key, Name = name, StateName = state, ImageUrl = "https://img/" + key, CoverUrl = "https://cover/" + key };

    private sealed class DownCatalog : ITripCityCatalog
    {
        public Task<TripCityCatalogSnapshot?> GetAsync(CancellationToken ct = default) => Task.FromResult<TripCityCatalogSnapshot?>(null);

        public Task<(bool Available, TripCityInfo? City)> FindAsync(long cityKey, CancellationToken ct = default) => Task.FromResult((false, (TripCityInfo?)null));

        public Task InvalidateAsync() => Task.CompletedTask;
    }

    private static DestinationCounts Counts(string storedJson, ITripCityCatalog catalog)
    {
        var store = new FeedCacheTests.MemoryStore();
        store.Values[OutingFeedKeys.DestinationsTop] = storedJson;
        var metrics = new OutingMetrics();
        return new DestinationCounts(null!, null!, new OutingFeedCache(store, metrics, NullLogger<OutingFeedCache>.Instance), catalog, metrics);
    }

    [Fact]
    public async Task Shared_counts_take_names_and_covers_from_the_catalog_and_drop_a_city_it_does_not_have()
    {
        var counts = Counts("""[{"k":1,"n":2},{"k":2,"n":5},{"k":3,"n":7},{"k":4,"n":2}]""",
            new FeedKit.Catalog(City(1, "Nainital"), City(2, "Almora"), City(4, "Bhimtal")));
        var top = await counts.TopAsync();
        Assert.Equal(new long[] { 2, 4, 1 }, top.Select(d => d.CityKey));
        Assert.Equal(new[] { "Almora", "Bhimtal", "Nainital" }, top.Select(d => d.Name));
        Assert.Equal(new[] { 5, 2, 2 }, top.Select(d => d.ActivePlans));
        Assert.Equal("Uttarakhand", top[0].State);
        Assert.Equal("https://img/2", top[0].ImageUrl);
        Assert.Equal("https://cover/2", top[0].CoverUrl);
    }

    [Fact]
    public async Task The_catalog_down_gives_an_empty_list()
        => Assert.Empty(await Counts("""[{"k":1,"n":2}]""", new DownCatalog()).TopAsync());

    [Fact]
    public async Task An_empty_shared_list_is_an_empty_answer()
        => Assert.Empty(await Counts("[]", new FeedKit.Catalog(City(1, "Nainital"))).TopAsync());

    // The see-all pages through every city with a plan: no city is cut, past the old cap of DestinationsMax too.
    [Fact]
    public async Task Every_city_with_a_plan_is_kept_in_order()
    {
        var n = OutingLimits.DestinationsMax * 3;
        var rows = string.Join(",", Enumerable.Range(1, n).Select(i => $$"""{"k":{{i}},"n":{{1000 - i}}}"""));
        var cities = Enumerable.Range(1, n).Select(i => City(i, "C" + i)).ToArray();
        var top = await Counts("[" + rows + "]", new FeedKit.Catalog(cities)).TopAsync();
        Assert.Equal(n, top.Count);
        Assert.Equal(Enumerable.Range(1, n).Select(i => (long)i), top.Select(d => d.CityKey));
    }

    private sealed class VersionedCatalog : ITripCityCatalog
    {
        public string Version { get; set; } = "1";
        public List<TripCityInfo> Cities { get; } = [];
        public int Finds { get; private set; }

        public Task<TripCityCatalogSnapshot?> GetAsync(CancellationToken ct = default)
            => Task.FromResult<TripCityCatalogSnapshot?>(new TripCityCatalogSnapshot { Version = Version, Cities = Cities.ToList() });

        public Task<(bool Available, TripCityInfo? City)> FindAsync(long cityKey, CancellationToken ct = default)
        {
            Finds++;
            return Task.FromResult((true, Cities.FirstOrDefault(c => c.CityKey == cityKey)));
        }

        public Task InvalidateAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task The_joined_list_is_kept_until_the_counts_or_the_catalog_version_change()
    {
        var catalog = new VersionedCatalog();
        catalog.Cities.Add(City(1, "Nainital"));
        catalog.Cities.Add(City(2, "Almora"));
        var counts = Counts("""[{"k":1,"n":2},{"k":2,"n":5}]""", catalog);

        Assert.Equal(2, (await counts.TopAsync()).Count);
        Assert.Equal(2, (await counts.TopAsync()).Count);
        Assert.Equal(2, catalog.Finds);

        catalog.Cities.RemoveAt(1);
        catalog.Version = "2";
        Assert.Equal(new long[] { 1 }, (await counts.TopAsync()).Select(d => d.CityKey));
        Assert.Equal(4, catalog.Finds);
    }

    [Fact]
    public void Order_is_plans_then_name_then_key()
    {
        var items = new[]
        {
            new DestinationDto { CityKey = 3, Name = "B", ActivePlans = 2 },
            new DestinationDto { CityKey = 2, Name = "A", ActivePlans = 2 },
            new DestinationDto { CityKey = 1, Name = "A", ActivePlans = 2 },
            new DestinationDto { CityKey = 9, Name = "Z", ActivePlans = 9 },
        };
        Assert.Equal(new long[] { 9, 1, 2 }, DestinationCounts.Order(items, 3).Select(d => d.CityKey));
    }
}

// The count statements on a real database. Needs RENTNEARBY_TEST_DB.
public class DestinationCountsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class CityRow
    {
        public long K { get; set; }
        public int N { get; set; }
    }

    [IntegrationFact]
    public async Task The_shared_count_is_live_public_plans_only()
    {
        var city = FeedKit.NewCity();
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await FeedKit.PlanAsync(ctx, owner, city);
        await FeedKit.PlanAsync(ctx, owner, city);
        await FeedKit.EventAsync(ctx, owner, city);
        await FeedKit.PlanAsync(ctx, owner, city, OutingVisibilities.Friends);
        await FeedKit.PlanAsync(ctx, owner, city, OutingVisibilities.InviteOnly);
        await FeedKit.PlanAsync(ctx, owner, city, change: t => t.LockedAt = DateTime.UtcNow);
        await FeedKit.PlanAsync(ctx, owner, city, change: t => t.HiddenByAdminAt = DateTime.UtcNow);

        // The statement of record, narrowed to this test's city.
        var sql = DestinationCounts.TopSql.Replace("GROUP BY", "AND t.\"CityKey\" = @city GROUP BY");
        var rows = await ctx.Database.SqlQueryRaw<CityRow>(sql, new NpgsqlParameter("city", city)).ToListAsync();
        Assert.Equal(2, Assert.Single(rows).N);
    }

    [IntegrationFact]
    public async Task Own_counts_only_my_live_public_plans_per_city()
    {
        var city = FeedKit.NewCity();
        var second = FeedKit.NewCity();
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, 2);
        var (me, other) = (ids[0], ids[1]);
        await FeedKit.PlanAsync(ctx, me, city);
        await FeedKit.PlanAsync(ctx, me, city);
        await FeedKit.PlanAsync(ctx, me, second);
        await FeedKit.EventAsync(ctx, me, city);
        await FeedKit.PlanAsync(ctx, me, city, OutingVisibilities.Friends);
        await FeedKit.PlanAsync(ctx, me, city, change: t => t.EndsAt = DateTime.UtcNow.AddMinutes(-1));
        await FeedKit.PlanAsync(ctx, other, city);

        await using var counting = Db.CreateCountingContext(out var counter);
        var own = await new DestinationCounts(counting, null!, null!, new FeedKit.Catalog(), new OutingMetrics()).OwnAsync(me);
        Assert.Equal(1, counter.Count);
        Assert.Equal(2, own[city]);
        Assert.Equal(1, own[second]);
        Assert.Equal(2, own.Count);
    }

    [IntegrationFact]
    public async Task The_shared_list_is_stored_as_json_and_read_from_the_store_next_time()
    {
        var store = new FeedCacheTests.MemoryStore();
        var metrics = new OutingMetrics();
        var cache = new OutingFeedCache(store, metrics, NullLogger<OutingFeedCache>.Instance);
        var pageCounter = new QueryCounter();
        ApplicationDbContext PageContext() => new(QueryCounterExtensions.CountingOptions(Db.ConnectionString!, pageCounter));
        await using var ctx = CreateContext();
        var counts = new DestinationCounts(ctx, FeedKit.Scopes(PageContext), cache, new FeedKit.Catalog(), metrics);

        await counts.TopAsync();
        Assert.Equal(1, pageCounter.Count);
        Assert.StartsWith("[", store.Values[OutingFeedKeys.DestinationsTop]);
        await counts.TopAsync();
        Assert.Equal(1, pageCounter.Count);
    }
}
