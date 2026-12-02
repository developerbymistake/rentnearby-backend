using RentNearBy.Infrastructure.Data;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

// The no-N+1 guard of the feed: a warm open (id page in the cache) is ONE statement, a cold open at most two (the page query
// on its own context + the overlay), whatever the number of cards. The session read of the request is the session cache of
// lane BE-8 (0 statements warm) and is not part of the reader. Needs RENTNEARBY_TEST_DB.
public class FeedStatementCountTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Warm_open_is_one_statement_and_cold_open_at_most_two()
    {
        var city = FeedKit.NewCity();
        Guid viewer;
        await using (var seed = CreateContext())
        {
            var ids = await BuddySeed.UsersAsync(seed, 2);
            viewer = ids[0];
            await SocialSeed.ProfileAsync(seed, ids[0]);
            await SocialSeed.ProfileAsync(seed, ids[1]);
            var members = await BuddySeed.UsersAsync(seed, 3);
            for (var i = 0; i < 20; i++)
            {
                var trip = await FeedKit.PlanAsync(seed, ids[1], city);
                if (i % 4 == 0) await BuddySeed.MembersAsync(seed, trip, ids[1], members);
            }
        }

        var store = new FeedCacheTests.MemoryStore();
        var pageCounter = new QueryCounter();
        ApplicationDbContext PageContext() => new(QueryCounterExtensions.CountingOptions(Db.ConnectionString!, pageCounter));

        await using (var cold = Db.CreateCountingContext(out var coldCounter))
        {
            var page = (await FeedKit.Reader(Db, cold, store: store, pageContext: PageContext).FeedAsync(viewer, FeedKit.Plans(city))).Page!;
            Assert.Equal(20, page.Items.Count);
            Assert.Equal(1, coldCounter.Count);
            Assert.Equal(1, pageCounter.Count);
        }

        pageCounter.Reset();
        await using (var warm = Db.CreateCountingContext(out var warmCounter))
        {
            var page = (await FeedKit.Reader(Db, warm, store: store, pageContext: PageContext).FeedAsync(viewer, FeedKit.Plans(city))).Page!;
            Assert.Equal(20, page.Items.Count);
            Assert.Equal(1, warmCounter.Count);
            Assert.Equal(0, pageCounter.Count);
        }
    }
}
