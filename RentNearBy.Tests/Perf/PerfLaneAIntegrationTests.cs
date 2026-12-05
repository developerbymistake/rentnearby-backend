using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.People;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Perf;

// Perf audit 2026-12-02, lane A (FIX_PLAN F-24, F-25, F-28) on a real database. Needs RENTNEARBY_TEST_DB.
public class PerfLaneAIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class Commands : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (Texts) Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private ApplicationDbContext ContextWith(IInterceptor interceptor)
        => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Db.ConnectionString!, o => o.UseNetTopologySuite())
            .AddInterceptors(interceptor)
            .Options);

    // ------------------------------------------------------------------ F-28 event feed gate

    private async Task<(Guid Viewer, Guid Owner)> PeopleAsync(long? viewerEventCity)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, 2);
        await SocialSeed.ProfileAsync(ctx, ids[0], eventCityKey: viewerEventCity);
        await SocialSeed.ProfileAsync(ctx, ids[1], SocialGenders.Female);
        return (ids[0], ids[1]);
    }

    private async Task<(FeedOutcome Outcome, int PageLoads, List<string> Commands)> EventFeedAsync(Guid viewer, long city, bool plus = false,
        IOwnDistrict? districts = null)
    {
        var commands = new Commands();
        var pageLoads = 0;
        await using var ctx = ContextWith(commands);
        var reader = FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4, plus), pageContext: () =>
        {
            Interlocked.Increment(ref pageLoads);
            return Db.CreateContext();
        }, districts: districts);
        var outcome = await reader.FeedAsync(viewer, FeedKit.Events(city));
        return (outcome, pageLoads, commands.Texts);
    }

    [IntegrationFact]
    public async Task A_viewer_without_an_event_city_is_refused_before_any_page_load_or_overlay_statement()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync(viewerEventCity: null);
        await using (var seed = CreateContext()) await FeedKit.EventAsync(seed, owner, city);

        var (outcome, pageLoads, commands) = await EventFeedAsync(viewer, city);

        Assert.False(outcome.Ok);
        Assert.Equal(SocialErrorTypes.LocationRequired, outcome.ErrorType);
        Assert.Equal(0, pageLoads);
        Assert.Single(commands);
        Assert.DoesNotContain(commands, c => c.Contains("unnest(@ids)", StringComparison.Ordinal));
    }

    [IntegrationFact]
    public async Task Events_of_another_city_without_travel_mode_are_refused_before_any_page_load_with_the_same_answer()
    {
        var home = FeedKit.NewCity();
        var away = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync(viewerEventCity: home);
        Guid ev;
        var districts = new FeedKit.Districts();
        await using (var seed = CreateContext())
        {
            var awayDistrict = await FeedKit.DistrictRowAsync(seed);
            districts.With(away, awayDistrict);
            ev = await FeedKit.EventAsync(seed, owner, away, t => t.DistrictId = awayDistrict.Id);
        }

        var (refused, pageLoads, commands) = await EventFeedAsync(viewer, away, districts: districts);

        Assert.Equal(SocialErrorTypes.PlusRequired, refused.ErrorType);
        Assert.Contains(PlusFeatures.TravelMode, System.Text.Json.JsonSerializer.Serialize(refused.ErrorData));
        Assert.Equal(0, pageLoads);
        Assert.Single(commands);
        Assert.DoesNotContain(commands, c => c.Contains("unnest(@ids)", StringComparison.Ordinal));

        // Travel mode on: the page loads and the event is served.
        var (served, loads, _) = await EventFeedAsync(viewer, away, plus: true, districts: districts);
        Assert.True(served.Ok, served.ErrorType);
        Assert.Equal(new[] { ev }, served.Page!.Items.Select(i => i.TripId));
        Assert.True(loads >= 1);
    }

    // ------------------------------------------------------------------ F-24 sent friend requests

    private async Task<List<Guid>> SeekersAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id); // batch-loop
        await ctx.Users.Where(u => ids.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-100)));
        return ids;
    }

    [IntegrationFact]
    public async Task Old_ended_requests_outside_the_range_change_neither_the_waiting_count_nor_the_sent_list()
    {
        var p = await SeekersAsync(6);
        List<Guid> fresh, declinedLive, endedShown;
        await using (var ctx = CreateContext())
        {
            fresh = await FriendSeed.RequestsAsync(ctx, p[0], [p[1]], age: TimeSpan.FromDays(1));
            // Declined 13 days ago: still silent-waiting until its expiry tomorrow.
            declinedLive = await FriendSeed.RequestsAsync(ctx, p[0], [p[2]], FriendRequestStatuses.Declined, TimeSpan.FromDays(13));
            // Expired 6 days ago (created 20 days ago): not waiting, still shown in the sent list.
            endedShown = await FriendSeed.RequestsAsync(ctx, p[0], [p[3]], FriendRequestStatuses.Expired, TimeSpan.FromDays(20));
            // Long gone: 60 and 85 days old, kept by retention only.
            await FriendSeed.RequestsAsync(ctx, p[0], [p[4]], FriendRequestStatuses.Declined, TimeSpan.FromDays(60));
            await FriendSeed.RequestsAsync(ctx, p[0], [p[5]], FriendRequestStatuses.Expired, TimeSpan.FromDays(85));
        }

        await using (var ctx = CreateContext())
        {
            // The two reads without the CreatedAt range (the rule before the fix) give the same rows.
            var waitingByExpiry = await ctx.Set<FriendRequest>().CountAsync(r => r.FromUserId == p[0] && r.ExpiresAt > DateTime.UtcNow
                && (r.Status == FriendRequestStatuses.Pending || r.Status == FriendRequestStatuses.Declined));
            Assert.Equal(2, waitingByExpiry);

            var kit = new FriendKit(ctx);
            var quota = (await kit.Quota.ReadAsync(p[0]))!;
            Assert.Equal(waitingByExpiry, quota.Waiting);
            Assert.Equal(FriendLimits.MaxWaitingSent, quota.WaitingMax);

            var sent = await kit.Lists.SentAsync(p[0], null, 20);
            Assert.Equal(fresh.Concat(declinedLive).Concat(endedShown).Order(), sent.Items.Select(i => i.RequestId).Order());
            Assert.Null(sent.NextCursor);
        }

        // Recent requests are all counted: 18 more reach the cap of 20 exactly.
        await using (var ctx = CreateContext())
        {
            var more = await BuddySeed.UsersAsync(ctx, FriendLimits.MaxWaitingSent - 2);
            foreach (var id in more) await SocialSeed.ProfileAsync(ctx, id); // batch-loop
            await FriendSeed.RequestsAsync(ctx, p[0], more, age: TimeSpan.FromDays(2));
        }
        await using (var ctx = CreateContext())
            Assert.Equal(FriendLimits.MaxWaitingSent, (await new FriendKit(ctx).Quota.ReadAsync(p[0]))!.Waiting);
    }

    // ------------------------------------------------------------------ F-25 Recommended with many friends

    [IntegrationFact]
    public async Task A_viewer_with_fifty_friends_still_gets_non_friend_people_and_never_himself_or_a_friend()
    {
        Guid viewer;
        List<Guid> friends, strangers;
        Guid friendOfFriend;
        await using (var ctx = CreateContext())
        {
            viewer = await PeopleKit.PersonAsync(ctx);
            friends = await PeopleKit.PeopleAsync(ctx, OutingLimits.RecommendedFriendsMax);
            strangers = await PeopleKit.PeopleAsync(ctx, 5);
            friendOfFriend = await PeopleKit.PersonAsync(ctx);
            await FriendSeed.FriendsAsync(ctx, viewer, friends);
            // The friends know each other (a ring) and one of them knows a person the viewer does not.
            for (var i = 0; i < friends.Count; i++) // batch-loop
                await FriendSeed.FriendsAsync(ctx, friends[i], [friends[(i + 1) % friends.Count]]);
            await FriendSeed.FriendsAsync(ctx, friends[0], [friendOfFriend]);
        }

        var pool = strangers.Concat(friends).Append(viewer).ToList();
        await using var read = CreateContext();
        var cards = await PeopleKit.Reader(Db, read, PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, pool)))
            .RecommendedAsync(PeopleKit.Viewer(viewer));
        var ids = cards.Select(c => c.UserId).ToList();

        Assert.Equal(strangers.Append(friendOfFriend).Order(), ids.Order());
        Assert.Equal(friendOfFriend, ids[0]);
        Assert.DoesNotContain(viewer, ids);
        Assert.DoesNotContain(ids, id => friends.Contains(id));
    }
}
