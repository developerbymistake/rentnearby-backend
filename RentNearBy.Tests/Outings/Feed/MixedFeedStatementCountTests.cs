using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

// Statement budget of the new shapes (EXPLORE_ARCH 11): warm = the head statement + ONE overlay, cold = + ONE page statement on
// its own context, whatever the number of cards; a district page adds nothing once the district lookups are memoised.
// Needs RENTNEARBY_TEST_DB.
public class MixedFeedStatementCountTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task A_city_list_is_head_plus_overlay_warm_and_one_page_statement_more_cold()
    {
        var city = FeedKit.NewCity();
        Guid viewer;
        await using (var seed = CreateContext())
        {
            var ids = await BuddySeed.UsersAsync(seed, 2);
            viewer = ids[0];
            await SocialSeed.ProfileAsync(seed, ids[0], eventCityKey: city);
            await SocialSeed.ProfileAsync(seed, ids[1]);
            for (var i = 0; i < 12; i++) await FeedKit.PlanAsync(seed, ids[1], city);
            for (var i = 0; i < 8; i++) await FeedKit.EventAsync(seed, ids[1], city);
        }

        var store = new FeedCacheTests.MemoryStore();
        var pageCounter = new QueryCounter();
        ApplicationDbContext PageContext() => new(QueryCounterExtensions.CountingOptions(Db.ConnectionString!, pageCounter));

        await using (var cold = Db.CreateCountingContext(out var coldCounter))
        {
            var page = (await FeedKit.Reader(Db, cold, store: store, pageContext: PageContext).FeedAsync(viewer, FeedKit.All(city))).Page!;
            Assert.Equal(20, page.Items.Count);
            Assert.Equal(2, coldCounter.Count);
            Assert.Equal(1, pageCounter.Count);
        }

        pageCounter.Reset();
        await using (var warm = Db.CreateCountingContext(out var warmCounter))
        {
            var page = (await FeedKit.Reader(Db, warm, store: store, pageContext: PageContext).FeedAsync(viewer, FeedKit.All(city))).Page!;
            Assert.Equal(20, page.Items.Count);
            Assert.Equal(2, warmCounter.Count);
            Assert.Equal(0, pageCounter.Count);
        }
    }

    [IntegrationFact]
    public async Task Rail_ids_read_the_shared_first_page_and_cards_are_one_overlay()
    {
        Guid viewer;
        await using (var seed = CreateContext())
        {
            var ids = await BuddySeed.UsersAsync(seed, 1);
            viewer = ids[0];
            await SocialSeed.ProfileAsync(seed, viewer);
        }
        var store = new FeedCacheTests.MemoryStore();
        var pageCounter = new QueryCounter();
        ApplicationDbContext PageContext() => new(QueryCounterExtensions.CountingOptions(Db.ConnectionString!, pageCounter));

        await using var ctx = Db.CreateCountingContext(out var counter);
        var reader = FeedKit.Reader(Db, ctx, store: store, pageContext: PageContext);
        var popular = await reader.RailIdsAsync(FeedSorts.Popular, EventScope.None, 10);
        var start = await reader.RailIdsAsync(FeedSorts.Start, EventScope.None, 10);
        Assert.Equal(2, pageCounter.Count);
        Assert.Equal(0, counter.Count);
        await reader.RailIdsAsync(FeedSorts.Start, EventScope.None, 10);
        Assert.Equal(2, pageCounter.Count);
        Assert.InRange(popular.Count, 0, 10);
        Assert.InRange(start.Count, 0, 10);

        await reader.CardsAsync(viewer, popular.Concat(start).Distinct().ToList());
        Assert.InRange(counter.Count, 0, 1);
    }
}
