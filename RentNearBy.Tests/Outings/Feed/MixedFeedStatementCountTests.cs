using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

public class MixedFeedStatementCountTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task A_city_list_is_head_plus_overlay_warm_and_one_page_statement_more_cold()
    {
        var city = FeedKit.NewCity();
        var districts = new FeedKit.Districts();
        Guid viewer;
        await using (var seed = CreateContext())
        {
            var district = await FeedKit.DistrictRowAsync(seed);
            districts.With(city, district);
            var ids = await BuddySeed.UsersAsync(seed, 2);
            viewer = ids[0];
            await SocialSeed.ProfileAsync(seed, ids[0], eventCityKey: city, ownDistrictId: district.Id);
            await SocialSeed.ProfileAsync(seed, ids[1]);
            for (var i = 0; i < 12; i++) await FeedKit.PlanAsync(seed, ids[1], city);
            for (var i = 0; i < 8; i++) await FeedKit.EventAsync(seed, ids[1], city, t => t.DistrictId = district.Id);
        }

        var store = new FeedCacheTests.MemoryStore();
        var pageCounter = new QueryCounter();
        ApplicationDbContext PageContext() => new(QueryCounterExtensions.CountingOptions(Db.ConnectionString!, pageCounter));

        await using (var cold = Db.CreateCountingContext(out var coldCounter))
        {
            var page = (await FeedKit.Reader(Db, cold, store: store, pageContext: PageContext, districts: districts).FeedAsync(viewer, FeedKit.All(city))).Page!;
            Assert.Equal(20, page.Items.Count);
            Assert.Equal(3, coldCounter.Count);
            Assert.Equal(1, pageCounter.Count);
        }

        pageCounter.Reset();
        await using (var warm = Db.CreateCountingContext(out var warmCounter))
        {
            var page = (await FeedKit.Reader(Db, warm, store: store, pageContext: PageContext, districts: districts).FeedAsync(viewer, FeedKit.All(city))).Page!;
            Assert.Equal(20, page.Items.Count);
            Assert.Equal(3, warmCounter.Count);
            Assert.Equal(0, pageCounter.Count);
        }
    }

    [IntegrationFact]
    public async Task Rail_ids_read_the_shared_first_page_plus_one_statement_of_the_viewers_own_rows()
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
        var popular = await reader.RailIdsAsync(viewer, FeedSorts.Popular, EventScope.None, 10);
        var start = await reader.RailIdsAsync(viewer, FeedSorts.Start, EventScope.None, 10);
        Assert.Equal(2, pageCounter.Count);
        Assert.Equal(2, counter.Count);
        await reader.RailIdsAsync(viewer, FeedSorts.Start, EventScope.None, 10);
        Assert.Equal(2, pageCounter.Count);
        counter.Reset();
        Assert.InRange(popular.Count, 0, 10);
        Assert.InRange(start.Count, 0, 10);

        await reader.CardsAsync(viewer, popular.Concat(start).Distinct().ToList());
        Assert.InRange(counter.Count, 0, 1);
    }
}
