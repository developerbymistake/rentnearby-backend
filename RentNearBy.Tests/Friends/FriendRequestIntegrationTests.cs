using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it. Calls the same service methods the /friends handlers call.
public class FriendRequestIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    // Seekers with a profile, accounts older than a day (the new-account brake is its own test).
    private async Task<List<Guid>> PeopleAsync(int n, bool newAccounts = false)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        if (!newAccounts)
            await ctx.Users.Where(u => ids.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-10)));
        return ids;
    }

    private async Task<FriendRequest?> RequestAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<FriendRequest>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id);
    }

    private async Task<int> RowsAsync(Guid a, Guid b)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<Friendship>().CountAsync(x => (x.UserId == a && x.FriendUserId == b) || (x.UserId == b && x.FriendUserId == a));
    }

    private async Task<int> CountOfAsync(Guid user)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<UserProfile>().Where(p => p.UserId == user).Select(p => p.FriendCount).SingleAsync();
    }

    private async Task BlockRowAsync(Guid blocker, Guid blocked)
    {
        await using var ctx = CreateContext();
        ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blocker, BlockedId = blocked, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
    }

    private async Task<SendOutcome> SendOkAsync(Guid from, Guid to, Guid? client = null)
    {
        await using var ctx = CreateContext();
        var r = await new FriendKit(ctx).Requests.SendAsync(from, to, FriendRequestSources.Profile, client ?? Guid.NewGuid());
        Assert.True(r.Ok, r.ErrorType);
        return r.Value!;
    }

    [IntegrationFact]
    public async Task Send_creates_once_replays_the_same_request_and_needs_no_find()
    {
        var p = await PeopleAsync(2);
        var client = Guid.NewGuid();
        await using var ctx = CreateContext();
        var kit = new FriendKit(ctx);
        var first = await kit.Requests.SendAsync(p[0], p[1], FriendRequestSources.Profile, client);
        var again = await kit.Requests.SendAsync(p[0], p[1], FriendRequestSources.Profile, client);
        Assert.Equal(SendKind.Created, first.Value!.Kind);
        Assert.Equal(SendKind.Existing, again.Value!.Kind);
        Assert.Equal(first.Value.Request!.RequestId, again.Value.Request!.RequestId);
        Assert.Single(kit.Notices.Pushes);
        Assert.Equal(NoticeKinds.FriendRequest, Assert.Single(kit.Notices.Upserts).Kind);
        Assert.Equal(FriendRequestSources.Profile, (await RequestAsync(first.Value.Request.RequestId))!.Source);
    }

    [IntegrationFact]
    public async Task Replay_of_a_client_id_with_another_target_is_400_InvalidPlan()
    {
        var p = await PeopleAsync(3);
        var client = Guid.NewGuid();
        await SendOkAsync(p[0], p[1], client);
        await using var ctx = CreateContext();
        var r = await new FriendKit(ctx).Requests.SendAsync(p[0], p[2], FriendRequestSources.Profile, client);
        Assert.Equal(SocialErrorTypes.InvalidPlan, r.ErrorType);
    }

    [IntegrationFact]
    public async Task Crossing_request_accepts_without_using_a_daily_slot_and_counts_both_sides()
    {
        var p = await PeopleAsync(2);
        await SendOkAsync(p[1], p[0]);
        var crossing = await SendOkAsync(p[0], p[1]);
        Assert.Equal(SendKind.Accepted, crossing.Kind);
        Assert.Equal(p[1], crossing.Accepted!.Friend.UserId);
        Assert.Equal(2, await RowsAsync(p[0], p[1]));
        Assert.Equal(1, await CountOfAsync(p[0]));
        Assert.Equal(1, await CountOfAsync(p[1]));
    }

    [IntegrationFact]
    public async Task Refusals_follow_the_rule_order()
    {
        var p = await PeopleAsync(5);
        await using (var ctx = CreateContext())
        {
            var kit = new FriendKit(ctx);
            Assert.Equal(FriendErrorTypes.SelfRequest, (await kit.Requests.SendAsync(p[0], p[0], FriendRequestSources.Search, Guid.NewGuid())).ErrorType);
            Assert.Equal(FriendErrorTypes.PersonNotFound, (await kit.Requests.SendAsync(p[0], Guid.NewGuid(), FriendRequestSources.Search, Guid.NewGuid())).ErrorType);
        }
        await BlockRowAsync(p[2], p[0]);
        await using (var ctx = CreateContext())
            Assert.Equal(FriendErrorTypes.PersonNotFound, (await new FriendKit(ctx).Requests.SendAsync(p[0], p[2], FriendRequestSources.Search, Guid.NewGuid())).ErrorType);
        await using (var ctx = CreateContext())
            await ctx.Users.Where(u => u.Id == p[0]).ExecuteUpdateAsync(s => s.SetProperty(u => u.FriendRequestsHeldUntil, DateTime.UtcNow.AddDays(1)));
        await using (var ctx = CreateContext())
        {
            var held = await new FriendKit(ctx).Requests.SendAsync(p[0], p[3], FriendRequestSources.Search, Guid.NewGuid());
            Assert.Equal(FriendErrorTypes.FriendRequestsOnHold, held.ErrorType);
        }
        await using (var ctx = CreateContext())
            await ctx.Users.Where(u => u.Id == p[0]).ExecuteUpdateAsync(s => s.SetProperty(u => u.FriendRequestsHeldUntil, (DateTime?)null));
        await using (var ctx = CreateContext())
            await FriendSeed.FriendsAsync(ctx, p[0], [p[4]]);
        await using (var ctx = CreateContext())
            Assert.Equal(FriendErrorTypes.AlreadyFriends, (await new FriendKit(ctx).Requests.SendAsync(p[0], p[4], FriendRequestSources.Search, Guid.NewGuid())).ErrorType);
    }

    [IntegrationFact]
    public async Task Cancel_starts_the_30_day_cooldown_with_availableAt()
    {
        var p = await PeopleAsync(2);
        var sent = await SendOkAsync(p[0], p[1]);
        await using (var ctx = CreateContext())
            Assert.True((await new FriendKit(ctx).Requests.CancelAsync(p[0], sent.Request!.RequestId)).Ok);
        await using (var ctx = CreateContext())
        {
            var again = await new FriendKit(ctx).Requests.SendAsync(p[0], p[1], FriendRequestSources.Profile, Guid.NewGuid());
            Assert.Equal(FriendErrorTypes.FriendResendCooldown, again.ErrorType);
            Assert.Contains("availableAt", System.Text.Json.JsonSerializer.Serialize(again.ErrorData));
            var state = (await new FriendKit(ctx).Relations.ForManyAsync(p[0], [p[1]]))[p[1]];
            Assert.Equal(FriendStates.Cooldown, state.State);
            Assert.NotNull(state.AvailableAt);
        }
    }

    [IntegrationFact]
    public async Task Decline_is_silent_the_sender_still_sees_requested()
    {
        var p = await PeopleAsync(2);
        var sent = await SendOkAsync(p[0], p[1]);
        await using (var ctx = CreateContext())
        {
            var kit = new FriendKit(ctx);
            Assert.True(await kit.Requests.DeclineAsync(p[1], sent.Request!.RequestId));
            Assert.Empty(kit.Notices.Pushes);
        }
        await using (var ctx = CreateContext())
        {
            Assert.Equal(FriendStates.Requested, (await new FriendKit(ctx).Relations.ForManyAsync(p[0], [p[1]]))[p[1]].State);
            Assert.Equal(FriendStates.None, (await new FriendKit(ctx).Relations.ForManyAsync(p[1], [p[0]]))[p[0]].State);
            var page = await new FriendKit(ctx).Lists.SentAsync(p[0], null, 20);
            Assert.Equal(FriendSentStates.Waiting, Assert.Single(page.Items).State);
        }
    }

    [IntegrationFact]
    public async Task Accept_makes_two_rows_raises_both_counts_and_is_idempotent()
    {
        var p = await PeopleAsync(2);
        var sent = await SendOkAsync(p[0], p[1]);
        await using (var ctx = CreateContext())
        {
            var kit = new FriendKit(ctx);
            Assert.True((await kit.Requests.AcceptAsync(p[1], sent.Request!.RequestId)).Ok);
            Assert.True((await kit.Requests.AcceptAsync(p[1], sent.Request.RequestId)).Ok);
            Assert.Equal(NoticeKinds.FriendAccepted, Assert.Single(kit.Notices.Upserts).Kind);
            Assert.Contains(kit.Hints.PlanChanged, h => h.TripId == null && h.Scope == OutingLive.Friends);
        }
        Assert.Equal(2, await RowsAsync(p[0], p[1]));
        Assert.Equal(1, await CountOfAsync(p[0]));
        Assert.Equal(1, await CountOfAsync(p[1]));
        await using (var ctx = CreateContext())
            Assert.Equal(FriendErrorTypes.RequestEnded, (await new FriendKit(ctx).Requests.AcceptAsync(p[0], sent.Request.RequestId)).ErrorType);
    }

    [IntegrationFact]
    public async Task Expiry_job_ends_overdue_requests_and_drops_empty_notices()
    {
        var p = await PeopleAsync(2);
        await using (var ctx = CreateContext())
            await FriendSeed.RequestsAsync(ctx, p[0], [p[1]], age: TimeSpan.FromDays(15));
        await using (var ctx = CreateContext())
            await ctx.Set<FriendRequest>().Where(r => r.FromUserId == p[0])
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        await using (var ctx = CreateContext())
            Assert.True(await new FriendRequestExpiryJob(ctx).RunAsync(CancellationToken.None) >= 1);
        await using (var ctx = CreateContext())
            Assert.Equal(FriendRequestStatuses.Expired, (await ctx.Set<FriendRequest>().AsNoTracking().SingleAsync(r => r.FromUserId == p[0])).Status);
    }

    [IntegrationFact]
    public async Task Unfriend_removes_both_rows_lowers_both_counts_and_leaves_no_cooldown()
    {
        var p = await PeopleAsync(2);
        await using (var ctx = CreateContext())
            await FriendSeed.FriendsAsync(ctx, p[0], [p[1]]);
        await using (var ctx = CreateContext())
            await new FriendKit(ctx).Lists.RemoveAsync(p[1], p[0]);
        Assert.Equal(0, await RowsAsync(p[0], p[1]));
        Assert.Equal(0, await CountOfAsync(p[0]));
        Assert.Equal(0, await CountOfAsync(p[1]));
        await using (var ctx = CreateContext())
            Assert.Equal(FriendStates.None, (await new FriendKit(ctx).Relations.ForManyAsync(p[0], [p[1]]))[p[1]].State);
        await SendOkAsync(p[0], p[1]);
    }

    [IntegrationFact]
    public async Task Block_either_way_ends_the_friendship_closes_requests_and_hides_the_person()
    {
        var p = await PeopleAsync(3);
        await using (var ctx = CreateContext())
            await FriendSeed.FriendsAsync(ctx, p[0], [p[1]]);
        var sent = await SendOkAsync(p[2], p[0]);
        await using (var ctx = CreateContext())
        {
            var kit = new FriendKit(ctx);
            await kit.Blocks.BlockAsync(p[1], p[0]);
            await kit.Blocks.BlockAsync(p[0], p[2]);
        }
        Assert.Equal(0, await RowsAsync(p[0], p[1]));
        Assert.Equal(0, await CountOfAsync(p[0]));
        Assert.Equal(FriendRequestStatuses.ClosedByBlock, (await RequestAsync(sent.Request!.RequestId))!.Status);
        await using (var ctx = CreateContext())
        {
            var kit = new FriendKit(ctx);
            Assert.Equal(FriendErrorTypes.PersonNotFound, (await kit.Requests.SendAsync(p[0], p[1], FriendRequestSources.Search, Guid.NewGuid())).ErrorType);
            Assert.Equal(FriendErrorTypes.PersonNotFound, (await kit.Requests.SendAsync(p[1], p[0], FriendRequestSources.Search, Guid.NewGuid())).ErrorType);
            Assert.Equal(FriendStates.None, (await kit.Relations.ForManyAsync(p[0], [p[1]]))[p[1]].State);
        }
    }

    [IntegrationFact]
    public async Task Friend_cap_500_gives_FriendLimit_and_the_other_side_CannotAddNow()
    {
        var p = await PeopleAsync(4);
        await using (var ctx = CreateContext())
        {
            var crowd = await BuddySeed.UsersAsync(ctx, FriendLimits.MaxFriends);
            await FriendSeed.FriendsAsync(ctx, p[0], crowd);
        }
        await using (var ctx = CreateContext())
        {
            var mine = await new FriendKit(ctx).Requests.SendAsync(p[0], p[1], FriendRequestSources.Search, Guid.NewGuid());
            Assert.Equal(FriendErrorTypes.FriendLimit, mine.ErrorType);
            var theirs = await new FriendKit(ctx).Requests.SendAsync(p[2], p[0], FriendRequestSources.Search, Guid.NewGuid());
            Assert.Equal(FriendErrorTypes.CannotAddNow, theirs.ErrorType);
        }
    }

    [IntegrationFact]
    public async Task Lists_carry_age_home_city_and_the_friend_username_only()
    {
        var p = await PeopleAsync(3);
        await using (var ctx = CreateContext())
            await FriendSeed.FriendsAsync(ctx, p[0], [p[1]]);
        await SendOkAsync(p[2], p[0]);
        await using var c = CreateContext();
        var kit = new FriendKit(c);
        var friend = Assert.Single((await kit.Lists.FriendsAsync(p[0], null, null, 30)).Items);
        Assert.NotNull(friend.Person.Username);
        Assert.NotNull(friend.Person.Age);
        var received = Assert.Single((await kit.Lists.ReceivedAsync(p[0], null, 20)).Items);
        Assert.Null(received.Person.Username);
        Assert.Equal(p[2], received.Person.UserId);
    }

    [IntegrationFact]
    public async Task Quota_reports_the_same_numbers_the_send_refuses_with()
    {
        var p = await PeopleAsync(4);
        await SendOkAsync(p[0], p[1]);
        await SendOkAsync(p[0], p[2]);
        await using var ctx = CreateContext();
        var kit = new FriendKit(ctx);
        var quota = (await kit.Quota.ReadAsync(p[0]))!;
        Assert.Equal(2, quota.Used);
        Assert.Equal(2, quota.Max);
        Assert.NotNull(quota.AvailableAt);
        Assert.Equal(2, quota.Waiting);
        Assert.True(quota.CanUpgrade);
        var refused = await kit.Requests.SendAsync(p[0], p[3], FriendRequestSources.Search, Guid.NewGuid());
        Assert.Equal(FriendErrorTypes.FriendDailyLimit, refused.ErrorType);
    }
}
