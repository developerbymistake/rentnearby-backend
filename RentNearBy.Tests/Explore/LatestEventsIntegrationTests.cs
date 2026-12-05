using RentNearBy.Core.Interfaces.Outings;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Explore;

// Explore home "Latest Events" against Postgres: the newest created events from anywhere that the public feed would show the
// viewer, and a Free traveller of another city can open one and ask to join. The database is kept between runs: the rows of
// the list test are dated after every row already in it and dated back when it ends, so no other newest-first test sees them
// on top. Needs RENTNEARBY_TEST_DB.
public class LatestEventsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static async Task<DateTime> AfterEveryTripAsync(ApplicationDbContext ctx)
    {
        var max = await ctx.Trips.MaxAsync(t => (DateTime?)t.CreatedAt) ?? DateTime.UtcNow;
        return DateTime.SpecifyKind(max, DateTimeKind.Utc).AddHours(1);
    }

    private static Action<Trip> At(DateTime from, int minutes, Action<Trip>? more = null) => t =>
    {
        t.CreatedAt = from.AddMinutes(minutes);
        more?.Invoke(t);
    };

    // The page is global and TTL-cached: a store that is down reads the database every time.
    private async Task<IReadOnlyList<OutingCardDto>> LatestAsync(Guid viewer)
    {
        await using var ctx = CreateContext();
        var reader = FeedKit.Reader(Db, ctx);
        var cards = await reader.CardsAsync(viewer, await reader.LatestEventIdsAsync(viewer, EventScope.All));
        return cards.Take(OutingLimits.LatestEventsMax).ToList();
    }

    [IntegrationFact]
    public async Task Newest_created_first_from_any_city_and_only_what_the_public_feed_shows()
    {
        await using var ctx = CreateContext();
        var viewer = await OutingJoinKit.SeekerAsync(ctx);
        // His own event city is none of the cities below: the list does not look at it.
        var profile = await ctx.Set<UserProfile>().FirstAsync(p => p.UserId == viewer);
        profile.EventCityKey = FeedKit.NewCity();
        await ctx.SaveChangesAsync();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var blockedByMe = await OutingJoinKit.SeekerAsync(ctx);
        var blocksMe = await OutingJoinKit.SeekerAsync(ctx);
        var from = await AfterEveryTripAsync(ctx);
        try
        {
            var shown = new List<Guid>();
            for (var i = 0; i < 6; i++) shown.Add(await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity(), At(from, i)));
            var womenOnly = await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity(), At(from, 6, t => t.JoinGender = JoinGenders.Women));

            // All newer than the ones above, none of them for this viewer except his own event (an owner card).
            await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity(), change: At(from, 20));
            var own = await FeedKit.EventAsync(ctx, viewer, FeedKit.NewCity(), At(from, 21));
            await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity(), At(from, 22, t => t.Visibility = OutingVisibilities.Friends));
            await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity(), At(from, 23, t => t.Visibility = OutingVisibilities.InviteOnly));
            await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity(), At(from, 24, t => t.LockedAt = DateTime.UtcNow));
            await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity(), At(from, 25, t => t.HiddenByAdminAt = DateTime.UtcNow));
            await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity(), At(from, 26, t => t.EndsAt = DateTime.UtcNow.AddMinutes(-1)));
            await FeedKit.EventAsync(ctx, blockedByMe, FeedKit.NewCity(), At(from, 27));
            await FeedKit.EventAsync(ctx, blocksMe, FeedKit.NewCity(), At(from, 28));
            await FeedKit.BlockAsync(ctx, viewer, blockedByMe);
            await FeedKit.BlockAsync(ctx, blocksMe, viewer);

            var latest = await LatestAsync(viewer);

            Assert.Equal(new[] { own, womenOnly, shown[5], shown[4], shown[3] }, latest.Select(c => c.TripId));
            Assert.Equal(OutingMyStates.Owner, latest[0].MyState);
            // Women-only is listed as on every public list; a man reads it as not open.
            Assert.Equal(OutingMyStates.NotOpen, latest[1].MyState);
            Assert.All(latest.Skip(2), c => Assert.Equal(OutingMyStates.None, c.MyState));
            Assert.All(latest, c => Assert.False(string.IsNullOrEmpty(c.City.Name)));
        }
        finally
        {
            var past = DateTime.UtcNow.AddYears(-1);
            await ctx.Trips.Where(t => t.CreatedAt >= from).ExecuteUpdateAsync(u => u.SetProperty(t => t.CreatedAt, past));
        }
    }

    [IntegrationFact]
    public async Task A_free_traveller_of_another_city_opens_the_event_page_and_asks_to_join()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var profile = ctx.Set<UserProfile>().First(p => p.UserId == me);
        profile.EventCityKey = FeedKit.NewCity();
        await ctx.SaveChangesAsync();
        var trip = await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity());
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(2));

        var page = await kit.Cards.PageAsync(me, trip);
        Assert.NotNull(page);

        var sent = await kit.Joins.SendAsync(me, trip, new JoinRequestBody { ClientRequestId = Guid.NewGuid() });
        Assert.True(sent.Ok, sent.ErrorType);
        Assert.Equal(OutingJoinStates.Requested, sent.Value!.State);
    }
}
