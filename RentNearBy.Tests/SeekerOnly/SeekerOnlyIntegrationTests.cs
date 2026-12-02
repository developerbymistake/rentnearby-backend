using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be3;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.SeekerOnly;

// PLAN_BE 6.5 sets 1-6 (contract BE-T6). Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it. Written, not run on the
// build PC. Calls the same service methods the handlers call; a role change is a plain RoleId update (nothing else moves).
public class SeekerOnlyIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        return await BuddySeed.UsersAsync(ctx, n);
    }

    private async Task SetRoleAsync(Guid userId, Guid roleId)
    {
        await using var ctx = CreateContext();
        await ctx.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.RoleId, roleId));
    }

    private async Task<string> UsernameAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return (await ctx.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Username).SingleAsync())!;
    }

    // Set 1: find by username of an owner-role account answers byte for byte like an unknown username.
    [IntegrationFact]
    public async Task Find_of_a_non_seeker_is_the_unknown_answer()
    {
        var p = await PeopleAsync(2);
        await SetRoleAsync(p[1], UserRoles.StayOwnerId);
        await using var ctx = CreateContext();
        var find = new FriendKit(ctx).Find;
        var owner = await find.FindAsync(p[0], await UsernameAsync(p[1]));
        var unknown = await find.FindAsync(p[0], "Bakhli#99999998");
        Assert.False(owner.Found);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Equal(JsonSerializer.Serialize(unknown, web), JsonSerializer.Serialize(owner, web));
    }

    // Set 2: a request to a Taxi Driver id is PersonNotFound and writes nothing.
    [IntegrationFact]
    public async Task Send_to_a_non_seeker_is_person_not_found_and_writes_nothing()
    {
        var p = await PeopleAsync(2);
        await SetRoleAsync(p[1], UserRoles.TaxiDriverId);
        await using var ctx = CreateContext();
        var kit = new FriendKit(ctx);
        var r = await kit.Requests.SendAsync(p[0], p[1], FriendRequestSources.Search, Guid.NewGuid());
        Assert.Equal(FriendErrorTypes.PersonNotFound, r.ErrorType);
        Assert.Empty(kit.Notices.Upserts);
        Assert.Empty(kit.Notices.Pushes);
        Assert.Equal(0, await ctx.Set<FriendRequest>().CountAsync(x => x.FromUserId == p[0]));
    }

    // Set 3: a pending request is hidden from both sides while one side is not a seeker, cannot be accepted, and is not deleted.
    [IntegrationFact]
    public async Task Pending_request_with_a_non_seeker_is_hidden_and_cannot_be_accepted()
    {
        var p = await PeopleAsync(2);
        Guid requestId;
        await using (var seed = CreateContext())
            requestId = (await FriendSeed.RequestsAsync(seed, p[0], [p[1]]))[0];

        await SetRoleAsync(p[1], UserRoles.StayOwnerId);
        await using (var ctx = CreateContext())
            Assert.Empty((await new FriendKit(ctx).Lists.SentAsync(p[0], null, 20)).Items);

        await SetRoleAsync(p[1], UserRoles.SeekerId);
        await SetRoleAsync(p[0], UserRoles.StayOwnerId);
        await using (var ctx = CreateContext())
        {
            var kit = new FriendKit(ctx);
            Assert.Empty((await kit.Lists.ReceivedAsync(p[1], null, 20)).Items);
            Assert.Equal(FriendErrorTypes.RequestEnded, (await kit.Requests.AcceptAsync(p[1], requestId)).ErrorType);
            Assert.Equal(0, await ctx.Set<Friendship>().CountAsync(x => x.UserId == p[1]));
            Assert.Equal(FriendRequestStatuses.Pending, (await ctx.Set<FriendRequest>().AsNoTracking().SingleAsync(x => x.Id == requestId)).Status);
        }

        await SetRoleAsync(p[0], UserRoles.SeekerId);
        await using (var ctx = CreateContext())
            Assert.Single((await new FriendKit(ctx).Lists.ReceivedAsync(p[1], null, 20)).Items);
    }

    // Set 4 (rewritten on OutingSeed / OutingJoinKit): a friend who is no longer a seeker is NotBuddy and gets no member row.
    [IntegrationFact]
    public async Task Invite_of_a_non_seeker_friend_is_not_buddy()
    {
        await using var ctx = CreateContext();
        var kit = new RentNearBy.Tests.Outings.Join.OutingJoinKit(ctx);
        var owner = await RentNearBy.Tests.Outings.Join.OutingJoinKit.SeekerAsync(ctx);
        var friend = await RentNearBy.Tests.Outings.Join.OutingJoinKit.SeekerAsync(ctx);
        await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var trip = await RentNearBy.Tests.Outings.Join.OutingJoinKit.OutingAsync(ctx, owner, RentNearBy.Core.Models.Outings.OutingVisibilities.InviteOnly);
        await SetRoleAsync(friend, UserRoles.TaxiDriverId);

        var r = await kit.Invites.InviteAsync(trip, owner, [friend]);
        Assert.True(r.Ok, r.ErrorType);
        Assert.Equal(InviteOutcomes.NotBuddy, Assert.Single(r.Value!.Results).Outcome);
        Assert.Equal(0, await ctx.Set<TripMember>().CountAsync(m => m.TripId == trip && m.UserId == friend));
    }

    // Set 5 (rewritten on OutingSeed / OutingJoinKit): an invite of an owner who is no longer a seeker reads as gone and cannot be
    // accepted; nothing is deleted, and once he is a seeker again the same invite is accepted.
    [IntegrationFact]
    public async Task Invite_of_a_non_seeker_owner_reads_as_gone_until_he_is_a_seeker_again()
    {
        await using var ctx = CreateContext();
        var kit = new RentNearBy.Tests.Outings.Join.OutingJoinKit(ctx);
        var owner = await RentNearBy.Tests.Outings.Join.OutingJoinKit.SeekerAsync(ctx);
        var guest = await RentNearBy.Tests.Outings.Join.OutingJoinKit.SeekerAsync(ctx);
        var trip = await RentNearBy.Tests.Outings.Join.OutingJoinKit.OutingAsync(ctx, owner, RentNearBy.Core.Models.Outings.OutingVisibilities.InviteOnly);
        var member = (await BuddySeed.MembersAsync(ctx, trip, owner, [guest], TripMemberStatuses.Invited))[0];
        await SetRoleAsync(owner, UserRoles.StayOwnerId);

        Assert.Equal(RentNearBy.Core.Models.Social.SocialErrorTypes.TripNotFound, (await kit.Invites.GetAsync(member, guest)).ErrorType);
        Assert.Equal(RentNearBy.Core.Models.Social.SocialErrorTypes.TripNotFound, (await kit.Invites.AcceptAsync(member, guest)).ErrorType);
        Assert.Equal(TripMemberStatuses.Invited, (await ctx.Set<TripMember>().AsNoTracking().SingleAsync(m => m.Id == member)).Status);

        await SetRoleAsync(owner, UserRoles.SeekerId);
        var accepted = await kit.Invites.AcceptAsync(member, guest);
        Assert.True(accepted.Ok, accepted.ErrorType);
        Assert.Equal(TripMemberStatuses.Joined, (await ctx.Set<TripMember>().AsNoTracking().SingleAsync(m => m.Id == member)).Status);
    }

    // Set 6 (R4): a role change hides the traveller notices and the buddy, deletes nothing, and a seeker again sees it all.
    [IntegrationFact]
    public async Task Role_change_round_trip_hides_and_brings_back()
    {
        var p = await PeopleAsync(2);
        await using (var seed = CreateContext())
        {
            await FriendSeed.FriendsAsync(seed, p[0], [p[1]]);
            var trip = await BuddySeed.TripAsync(seed, p[0]);
            await BuddySeed.NoticesAsync(seed, p[0], [(NoticeKinds.FriendAccepted, NoticeKinds.NoTrip), (NoticeKinds.PlanLimitsChanged, NoticeKinds.NoTrip)]);
            await BuddySeed.NoticesAsync(seed, p[0], [(NoticeKinds.PlanJoined, trip)]);
        }

        await SetRoleAsync(p[0], UserRoles.StayOwnerId);
        await using (var ctx = CreateContext())
        {
            var reader = new NoticeReader(ctx);
            var page = await reader.PageAsync(p[0], seeker: false, null, 20);
            Assert.Equal([NoticeKinds.PlanLimitsChanged], page.Items.Select(i => i.Kind));
            Assert.Equal(1, await reader.UnreadCountAsync(p[0], seeker: false));
            await reader.MarkAllReadAsync(p[0], seeker: false);
            Assert.Equal(3, await ctx.Set<UserNotice>().CountAsync(n => n.UserId == p[0]));
            Assert.Equal(2, await ctx.Set<UserNotice>().CountAsync(n => n.UserId == p[0] && n.ReadAt == null));
            Assert.Empty((await new FriendKit(ctx).Lists.FriendsAsync(p[1], null, null, 50)).Items);
            Assert.Equal(2, await ctx.Set<Friendship>().CountAsync(x => x.UserId == p[0] || x.UserId == p[1]));
        }

        await SetRoleAsync(p[0], UserRoles.SeekerId);
        await using (var ctx = CreateContext())
        {
            var reader = new NoticeReader(ctx);
            Assert.Equal(3, (await reader.PageAsync(p[0], seeker: true, null, 20)).Items.Count);
            Assert.Equal(2, await reader.UnreadCountAsync(p[0], seeker: true));
            var buddies = (await new FriendKit(ctx).Lists.FriendsAsync(p[1], null, null, 50));
            Assert.Equal(p[0], Assert.Single(buddies.Items).Person.UserId);
        }
    }
}
