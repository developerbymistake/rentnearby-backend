using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Friends;

namespace RentNearBy.Tests.Outings.Join;

// Friend invites, the invite link (redeem, rotate, gender-limited request, used-up, ban), members, banned list and unban
// (06 sections 5, 6.1; ARCH 5.11). Needs RENTNEARBY_TEST_DB; skipped without it.
public class InviteFlowIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> CodeAsync(Guid trip)
    {
        await using var ctx = CreateContext();
        return await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
    }

    private static RedeemInviteRequest Redeem(Guid code) => new() { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() };

    [IntegrationFact]
    public async Task Invite_candidates_are_friends_only_and_an_invite_accept_joins()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var friend = await OutingJoinKit.SeekerAsync(ctx);
        var stranger = await OutingJoinKit.SeekerAsync(ctx);
        await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);

        var candidates = await kit.Invites.CandidatesAsync(owner, trip, null, null, 30);
        Assert.True(candidates.Ok);
        Assert.Equal([friend], candidates.Value!.Items.Select(c => c.Person.UserId).ToList());
        Assert.Equal(InviteCandidateStates.None, candidates.Value.Items[0].State);

        var invited = await kit.Invites.InviteAsync(trip, owner, [friend, stranger]);
        Assert.True(invited.Ok, invited.ErrorType);
        Assert.Equal(InviteOutcomes.Invited, invited.Value!.Results.Single(r => r.UserId == friend).Outcome);
        Assert.Equal(InviteOutcomes.NotBuddy, invited.Value.Results.Single(r => r.UserId == stranger).Outcome);
        var memberId = invited.Value.Results.Single(r => r.UserId == friend).MemberId!.Value;

        var read = await kit.Invites.GetAsync(memberId, friend);
        Assert.True(read.Ok);
        Assert.Equal(OutingMyStates.Invited, read.Value!.Outing.MyState);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Invites.GetAsync(memberId, stranger)).ErrorType);

        var accepted = await kit.Invites.AcceptAsync(memberId, friend);
        Assert.True(accepted.Ok, accepted.ErrorType);
        Assert.Equal(1, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        Assert.True(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == owner && n.Kind == NoticeKinds.PlanJoined));
    }

    [IntegrationFact]
    public async Task Link_redeem_joins_a_private_outing_and_takes_one_use()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var guest = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);
        var code = await CodeAsync(trip);
        await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(u => u.SetProperty(t => t.About, "Lake walk, cafe hopping and a slow weekend."));

        var preview = await kit.Links.PreviewAsync(guest, code.ToString("N"));
        Assert.True(preview.Ok, preview.ErrorType);
        Assert.True(preview.Value!.CanRedeem);
        Assert.Equal(InviteRedeemModes.Join, preview.Value.RedeemMode);
        Assert.Equal("Lake walk, cafe hopping and a slow weekend.", preview.Value.About);

        var joined = await kit.Links.RedeemAsync(guest, Redeem(code));
        Assert.True(joined.Ok, joined.ErrorType);
        Assert.Equal(OutingJoinStates.Joined, joined.Value!.State);
        Assert.Equal(1, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.InviteLinkUses).SingleAsync());
        Assert.Equal(TripJoinedVia.Link, await ctx.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == guest).Select(m => m.JoinedVia).SingleAsync());
        Assert.True(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == owner && n.Kind == NoticeKinds.LinkJoined));
    }

    [IntegrationFact]
    public async Task Gender_limited_link_redeem_creates_a_request_not_a_member()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx, SocialGenders.Female);
        var guest = await OutingJoinKit.SeekerAsync(ctx, SocialGenders.Female);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, JoinGenders.Women);
        var kit = new OutingJoinKit(ctx);

        var result = await kit.Links.RedeemAsync(guest, Redeem(await CodeAsync(trip)));
        Assert.True(result.Ok, result.ErrorType);
        Assert.Equal(OutingJoinStates.Requested, result.Value!.State);
        Assert.Equal(0, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        Assert.True(await ctx.Set<TripJoinRequest>().AnyAsync(r => r.TripId == trip && r.RequesterId == guest && r.ViaLink));
    }

    [IntegrationFact]
    public async Task Wrong_rotated_and_public_codes_never_join()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var guest = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Friends);
        var pub = await OutingJoinKit.OutingAsync(ctx, owner);
        var kit = new OutingJoinKit(ctx);
        var old = await CodeAsync(trip);

        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Links.RedeemAsync(guest, Redeem(Guid.NewGuid()))).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Links.PreviewAsync(guest, "not-a-code")).ErrorType);
        var rotated = await kit.Links.RotateAsync(owner, trip, null);
        Assert.True(rotated.Ok);
        Assert.DoesNotContain(old.ToString("N"), rotated.Value!.Url);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Links.RedeemAsync(guest, Redeem(old))).ErrorType);
        Assert.Equal(SocialErrorTypes.UseJoinRequest, (await kit.Links.RedeemAsync(guest, Redeem(await CodeAsync(pub)))).ErrorType);
        Assert.Equal(SocialErrorTypes.UseJoinRequest, (await kit.Links.GetAsync(owner, pub, null)).ErrorType);
    }

    [IntegrationFact]
    public async Task A_used_up_link_answers_the_same_404()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: 1);
        var kit = new OutingJoinKit(ctx);
        var code = await CodeAsync(trip);

        Assert.True((await kit.Links.RedeemAsync(await OutingJoinKit.SeekerAsync(ctx), Redeem(code))).Ok);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Links.RedeemAsync(await OutingJoinKit.SeekerAsync(ctx), Redeem(code))).ErrorType);
    }

    [IntegrationFact]
    public async Task Removing_a_link_member_bans_him_rotates_the_link_and_unban_lets_him_back()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var guest = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);
        var code = await CodeAsync(trip);
        Assert.True((await kit.Links.RedeemAsync(guest, Redeem(code))).Ok);

        var removed = await kit.Members.RemoveAsync(trip, owner, guest);
        Assert.True(removed.Ok, removed.ErrorType);
        Assert.Contains((guest, trip), kit.Watch.Ended);
        Assert.NotEqual(code, await CodeAsync(trip));
        Assert.Equal(0, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        Assert.True(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == guest && n.Kind == NoticeKinds.MemberRemoved));

        var banned = await kit.Members.BannedAsync(trip, owner, null, 30);
        Assert.Equal([guest], banned.Value!.Items.Select(b => b.Person.UserId).ToList());
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Links.RedeemAsync(guest, Redeem(await CodeAsync(trip)))).ErrorType);

        Assert.True((await kit.Members.UnbanAsync(trip, owner, guest)).Ok);
        Assert.True((await kit.Links.RedeemAsync(guest, Redeem(await CodeAsync(trip)))).Ok);
    }

    [IntegrationFact]
    public async Task Members_list_has_the_owner_as_admin_and_hides_a_blocked_co_member()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var a = await OutingJoinKit.SeekerAsync(ctx);
        var b = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);
        var code = await CodeAsync(trip);
        Assert.True((await kit.Links.RedeemAsync(a, Redeem(code))).Ok);
        Assert.True((await kit.Links.RedeemAsync(b, Redeem(code))).Ok);
        ctx.Set<RentNearBy.Core.Entities.UserBlock>().Add(new RentNearBy.Core.Entities.UserBlock { Id = Guid.NewGuid(), BlockerId = a, BlockedId = b, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();

        var page = await kit.Members.MembersAsync(trip, a, null, 30);
        Assert.True(page.Ok);
        Assert.Equal(OutingMemberRoles.Admin, page.Value!.Items[0].Role);
        Assert.Equal(owner, page.Value.Items[0].UserId);
        var hidden = page.Value.Items.Single(i => i.UserId is null);
        Assert.Equal("Traveller", hidden.Name);
        Assert.Null(hidden.PhotoUrl);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Members.MembersAsync(trip, await OutingJoinKit.SeekerAsync(ctx), null, 30)).ErrorType);
    }

    [IntegrationFact]
    public async Task Leave_gives_the_seat_back_and_the_owner_cannot_leave()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var guest = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);
        Assert.True((await kit.Links.RedeemAsync(guest, Redeem(await CodeAsync(trip)))).Ok);

        Assert.True((await kit.Members.LeaveAsync(trip, guest)).Ok);
        Assert.Contains((guest, trip), kit.Watch.Ended);
        Assert.Equal(0, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Members.LeaveAsync(trip, owner)).ErrorType);
        Assert.True(await ctx.Set<ChatRoomMember>().AnyAsync(m => m.UserId == guest && m.LeftAt != null));
    }

    // VR1-05: the daily invite cap spans every outing of the owner. 25 sent today, then 5 + 5 on two outings at the same time:
    // the sender lock serialises the two, exactly one batch goes out and the day ends at 30.
    [IntegrationFact]
    public async Task Invite_cap_holds_across_two_outings_in_parallel()
    {
        Guid owner, x, y;
        List<Guid> first, second;
        await using (var ctx = CreateContext())
        {
            owner = await OutingJoinKit.SeekerAsync(ctx);
            var earlier = new List<Guid>();
            for (var i = 0; i < 25; i++) earlier.Add(await OutingJoinKit.SeekerAsync(ctx));
            first = [];
            second = [];
            for (var i = 0; i < 5; i++) first.Add(await OutingJoinKit.SeekerAsync(ctx));
            for (var i = 0; i < 5; i++) second.Add(await OutingJoinKit.SeekerAsync(ctx));
            await FriendSeed.FriendsAsync(ctx, owner, [.. earlier, .. first, .. second]);
            x = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
            y = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
            await InviteAcrossAsync(ctx, owner, earlier);
        }

        var batches = new[] { (Trip: x, Ids: first), (Trip: y, Ids: second) };
        var results = await Task.WhenAll(batches.Select(async b =>
        {
            await using var ctx = CreateContext();
            return await new OutingJoinKit(ctx).Invites.InviteAsync(b.Trip, owner, b.Ids);
        }));
        Assert.Equal(1, results.Count(r => r.Ok));
        Assert.Equal(SocialErrorTypes.TooManyRequests, results.Single(r => !r.Ok).ErrorType);
        await using var check = CreateContext();
        Assert.Equal(OutingLimits.InvitesPerDay, await SentTodayAsync(check, owner));
    }

    [IntegrationFact]
    public async Task Invite_cap_refuses_the_31st_invite_of_the_day()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var friends = new List<Guid>();
        for (var i = 0; i < 31; i++) friends.Add(await OutingJoinKit.SeekerAsync(ctx));
        await FriendSeed.FriendsAsync(ctx, owner, friends);
        var b = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);

        await InviteAcrossAsync(ctx, owner, friends.Take(30).ToList());
        Assert.Equal(SocialErrorTypes.TooManyRequests, (await kit.Invites.InviteAsync(b, owner, [friends[30]])).ErrorType);
        Assert.Equal(OutingLimits.InvitesPerDay, await SentTodayAsync(ctx, owner));
    }

    // One outing holds at most SeatsMax invites, so a day's invites are spread over several.
    private static async Task InviteAcrossAsync(RentNearBy.Infrastructure.Data.ApplicationDbContext ctx, Guid owner, List<Guid> ids)
    {
        foreach (var batch in ids.Chunk(OutingLimits.SeatsMax))
        {
            var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: OutingLimits.SeatsMax);
            var sent = await new OutingJoinKit(ctx).Invites.InviteAsync(trip, owner, batch);
            Assert.True(sent.Ok, sent.ErrorType);
        }
    }

    private static Task<int> SentTodayAsync(RentNearBy.Infrastructure.Data.ApplicationDbContext ctx, Guid owner)
    {
        var since = DateTime.UtcNow.AddHours(-24);
        return ctx.Set<TripMember>().CountAsync(m => m.InvitedByUserId == owner && m.InvitedAt > since && m.JoinedVia == TripJoinedVia.Invite);
    }

    // SEC-13: a link redeem that already worked answers joined on a retry, even when it used the last use of the code.
    [IntegrationFact]
    public async Task Link_redeem_replay_answers_joined_even_after_the_last_use()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var guest = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: 1);
        var kit = new OutingJoinKit(ctx);
        var body = Redeem(await CodeAsync(trip));

        Assert.Equal(OutingJoinStates.Joined, (await kit.Links.RedeemAsync(guest, body)).Value!.State);
        var again = await kit.Links.RedeemAsync(guest, body);
        Assert.True(again.Ok, again.ErrorType);
        Assert.Equal(OutingJoinStates.Joined, again.Value!.State);
        Assert.Equal(trip, again.Value.TripId);
        Assert.Equal(1, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
    }

    // SEC-13, parallel: two redeems of one caller with the same body; the one that waits on the lock reads him joined.
    [IntegrationFact]
    public async Task Parallel_redeems_of_one_caller_answer_joined_and_take_one_seat()
    {
        Guid trip, guest;
        RedeemInviteRequest body;
        await using (var ctx = CreateContext())
        {
            var owner = await OutingJoinKit.SeekerAsync(ctx);
            guest = await OutingJoinKit.SeekerAsync(ctx);
            trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: 2);
            body = Redeem(await CodeAsync(trip));
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            await using var ctx = CreateContext();
            return await new OutingJoinKit(ctx).Links.RedeemAsync(guest, body);
        }));
        Assert.All(results, r => Assert.True(r.Ok ? r.Value!.State == OutingJoinStates.Joined : r.ErrorType == SocialErrorTypes.TooManyRequests, r.ErrorType));
        Assert.Contains(results, r => r.Ok);
        await using var check = CreateContext();
        Assert.Equal(1, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        Assert.Equal(1, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.InviteLinkUses).SingleAsync());
    }

    // VR2-01, parallel, request mode: a retry of a women-only link request with the same client id answers the first request.
    [IntegrationFact]
    public async Task Parallel_link_requests_of_one_caller_answer_the_same_request()
    {
        Guid trip, guest;
        RedeemInviteRequest body;
        await using (var ctx = CreateContext())
        {
            var owner = await OutingJoinKit.SeekerAsync(ctx, SocialGenders.Female);
            guest = await OutingJoinKit.SeekerAsync(ctx, SocialGenders.Female);
            trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, JoinGenders.Women);
            body = Redeem(await CodeAsync(trip));
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            await using var ctx = CreateContext();
            return await new OutingJoinKit(ctx).Links.RedeemAsync(guest, body);
        }));
        Assert.All(results, r => Assert.True(r.Ok ? r.Value!.State == OutingJoinStates.Requested : r.ErrorType == SocialErrorTypes.TooManyRequests, r.ErrorType));
        await using var check = CreateContext();
        var id = await check.Set<TripJoinRequest>().Where(r => r.TripId == trip && r.RequesterId == guest).Select(r => r.Id).SingleAsync();
        Assert.All(results.Where(r => r.Ok), r => Assert.Equal(id, r.Value!.RequestId));
        Assert.Contains(results, r => r.Ok);
    }

    // SEC-15 (T2, T3): every owner-only member route answers the one 404 to anyone else and changes nothing.
    [IntegrationFact]
    public async Task Member_routes_of_another_plan_are_404_for_a_non_owner()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var member = await OutingJoinKit.SeekerAsync(ctx);
        var banned = await OutingJoinKit.SeekerAsync(ctx);
        var stranger = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);
        var code = await CodeAsync(trip);
        Assert.True((await kit.Links.RedeemAsync(member, Redeem(code))).Ok);
        Assert.True((await kit.Links.RedeemAsync(banned, Redeem(code))).Ok);
        Assert.True((await kit.Members.RemoveAsync(trip, owner, banned)).Ok);

        foreach (var caller in new[] { stranger, member })
        {
            var target = caller == member ? stranger : member;
            Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Members.RemoveAsync(trip, caller, target)).ErrorType);
            Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Members.BannedAsync(trip, caller, null, 30)).ErrorType);
            Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Members.UnbanAsync(trip, caller, banned)).ErrorType);
            Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Members.ExpenseCountAsync(trip, caller, member)).ErrorType);
        }
        await using var check = CreateContext();
        Assert.Equal(TripMemberStatuses.Joined, await check.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == member).Select(m => m.Status).SingleAsync());
        Assert.Equal(TripMemberStatuses.Removed, await check.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == banned).Select(m => m.Status).SingleAsync());
        Assert.Equal(1, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
    }
}
