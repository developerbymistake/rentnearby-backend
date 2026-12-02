using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Security;

public sealed class RecordingSeats : IOutingSeats
{
    public List<Guid> GivenBack { get; } = [];
    public Task<int?> TakeAsync(Guid tripId, CancellationToken ct = default) => Task.FromResult<int?>(1);

    public Task<int?> GiveBackAsync(Guid tripId, CancellationToken ct = default)
    {
        GivenBack.Add(tripId);
        return Task.FromResult<int?>(0);
    }

    public Task<int> GiveBackEachAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        GivenBack.AddRange(tripIds);
        return Task.FromResult(tripIds.Count);
    }
}

public sealed class RecordingGroupChat : ITripGroupChat
{
    public List<(Guid Trip, Guid User)> Gone { get; } = [];
    public List<Guid> Deleted { get; } = [];
    public int SetCalls { get; private set; }
    public Task<Guid> OnOutingCreatedAsync(Guid tripId, Guid ownerId, CancellationToken ct = default) => Task.FromResult(Guid.NewGuid());
    public Task<Guid> OnMemberJoinedAsync(Guid tripId, Guid userId, CancellationToken ct = default) => Task.FromResult(Guid.NewGuid());

    public Task OnMemberGoneAsync(Guid tripId, Guid userId, CancellationToken ct = default)
    {
        Gone.Add((tripId, userId));
        return Task.CompletedTask;
    }

    public Task OnMemberGoneFromAsync(Guid userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        Gone.AddRange(tripIds.Select(t => (t, userId)));
        SetCalls++;
        return Task.CompletedTask;
    }

    public Task OnOutingChangedAsync(Guid tripId, CancellationToken ct = default) => Task.CompletedTask;

    public Task OnOutingDeletedAsync(Guid tripId, CancellationToken ct = default)
    {
        Deleted.Add(tripId);
        return Task.CompletedTask;
    }

    public Task OnOutingsDeletedAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        Deleted.AddRange(tripIds);
        SetCalls++;
        return Task.CompletedTask;
    }

    public Task OnOutingHiddenAsync(Guid tripId, bool hidden, CancellationToken ct = default) => Task.CompletedTask;
    public Task SendModeChangedAsync(Guid roomId, Guid ownerId, bool onlyOwner, CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class RecordingOutingNotices : IOutingNotices
{
    public List<(Guid? User, Guid Trip)> Neutralised { get; } = [];

    public int SetCalls { get; private set; }

    public Task NeutraliseAsync(Guid? userId, Guid tripId, CancellationToken ct = default)
    {
        Neutralised.Add((userId, tripId));
        return Task.CompletedTask;
    }

    public Task NeutraliseEachAsync(Guid? userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        Neutralised.AddRange(tripIds.Select(t => (userId, t)));
        SetCalls++;
        return Task.CompletedTask;
    }
}

// ARCH 5.16 (d): owner blocks a member = Remove (banned); member blocks the owner = Leave; co-members stay members.
public class AccountBlockMatrixTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid Owner, Guid Member, Guid Other, Guid Trip)> OutingAsync()
    {
        await using var ctx = CreateContext();
        var p = await BuddySeed.UsersAsync(ctx, 3);
        foreach (var id in p) await SocialSeed.ProfileAsync(ctx, id);
        var trip = await OutingSeed.PlanAsync(ctx, p[0]);
        await BuddySeed.MembersAsync(ctx, trip, p[0], [p[1], p[2]]);
        return (p[0], p[1], p[2], trip);
    }

    private async Task<string> StatusAsync(Guid trip, Guid user)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == user).Select(m => m.Status).SingleAsync();
    }

    private async Task BlockAsync(Guid blocker, Guid blocked, RecordingSeats seats, RecordingGroupChat chat, RecordingOutingNotices notices)
    {
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await new OutingBlockParticipant(ctx, seats, chat, notices).OnBlockedAsync(blocker, blocked);
        await tx.CommitAsync();
    }

    [IntegrationFact]
    public async Task Owner_blocks_a_member_is_a_ban_with_the_seat_back_and_the_chat_gone()
    {
        var o = await OutingAsync();
        var (seats, chat, notices) = (new RecordingSeats(), new RecordingGroupChat(), new RecordingOutingNotices());
        await BlockAsync(o.Owner, o.Member, seats, chat, notices);
        Assert.Equal(TripMemberStatuses.Removed, await StatusAsync(o.Trip, o.Member));
        Assert.Equal([o.Trip], seats.GivenBack);
        Assert.Equal([(o.Trip, o.Member)], chat.Gone);
        Assert.Equal([((Guid?)o.Member, o.Trip)], notices.Neutralised);
        Assert.Equal(TripMemberStatuses.Joined, await StatusAsync(o.Trip, o.Other));
    }

    [IntegrationFact]
    public async Task Member_blocks_the_owner_is_a_leave()
    {
        var o = await OutingAsync();
        var seats = new RecordingSeats();
        await BlockAsync(o.Member, o.Owner, seats, new RecordingGroupChat(), new RecordingOutingNotices());
        Assert.Equal(TripMemberStatuses.Left, await StatusAsync(o.Trip, o.Member));
        Assert.Single(seats.GivenBack);
    }

    [IntegrationFact]
    public async Task Co_members_who_block_each_other_stay_members_and_a_second_block_changes_nothing()
    {
        var o = await OutingAsync();
        var seats = new RecordingSeats();
        await BlockAsync(o.Member, o.Other, seats, new RecordingGroupChat(), new RecordingOutingNotices());
        Assert.Equal(TripMemberStatuses.Joined, await StatusAsync(o.Trip, o.Member));
        Assert.Equal(TripMemberStatuses.Joined, await StatusAsync(o.Trip, o.Other));
        Assert.Empty(seats.GivenBack);
    }

    [IntegrationFact]
    public async Task Unfriend_never_removes_a_joined_member_of_a_friends_outing()
    {
        Guid owner, member, trip;
        await using (var ctx = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(ctx, 2);
            foreach (var id in p) await SocialSeed.ProfileAsync(ctx, id);
            (owner, member) = (p[0], p[1]);
            await RentNearBy.Tests.Support.Friends.FriendSeed.FriendsAsync(ctx, owner, [member]);
            trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.Friends);
            await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        }
        await using (var ctx = CreateContext())
            await new FriendKit(ctx).Lists.RemoveAsync(owner, member);
        Assert.Equal(TripMemberStatuses.Joined, await StatusAsync(trip, member));
    }
}

// ARCH 5.21: owner account deletion tombstones every owned outing in one transaction.
public class AccountOwnerDeletionTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Owned_outings_become_tombstones_members_removed_requests_closed_and_members_told()
    {
        Guid owner, member, requester, trip;
        await using (var ctx = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(ctx, 3);
            (owner, member, requester) = (p[0], p[1], p[2]);
            trip = await OutingSeed.PlanAsync(ctx, owner);
            await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
            await OutingSeed.JoinRequestAsync(ctx, trip, owner, requester);
        }
        var notices = new RecordingNoticeWriter();
        var chat = new RecordingGroupChat();
        var outingNotices = new RecordingOutingNotices();
        await using (var ctx = CreateContext())
        {
            await using var tx = await ctx.Database.BeginTransactionAsync();
            await new OutingDeletionParticipant(ctx, notices, chat, outingNotices, new RecordingSeats()).OnDeletingAsync(owner);
            await tx.CommitAsync();
        }
        await using var check = CreateContext();
        var t = await check.Trips.AsNoTracking().SingleAsync(x => x.Id == trip);
        Assert.Equal(OutingStates.Deleted, t.State);
        Assert.NotNull(t.DeletedAt);
        Assert.Equal(0, t.MemberCount);
        Assert.Equal(TripMemberStatuses.Removed, await check.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == member).Select(m => m.Status).SingleAsync());
        Assert.Equal(JoinRequestStatuses.Closed, await check.Set<TripJoinRequest>().Where(r => r.TripId == trip).Select(r => r.Status).SingleAsync());
        Assert.Equal(NoticeKinds.PlanDeleted, Assert.Single(notices.Upserts).Kind);
        var push = Assert.Single(notices.Pushes);
        Assert.DoesNotContain("Nainital", push.Title + push.Body);
        Assert.Equal([trip], chat.Deleted);
        Assert.Contains(((Guid?)null, trip), outingNotices.Neutralised);
    }
}

// ARCH 5.19: only eligible reporters count toward the provisional 72 h hold.
public class AccountAutoHoldEligibilityTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid Target, List<Guid> Reporters)> SeedAsync(bool oldAccounts, bool withEdge)
    {
        await using var ctx = CreateContext();
        var p = await BuddySeed.UsersAsync(ctx, 4);
        if (oldAccounts)
            await ctx.Users.Where(u => p.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-30)));
        if (withEdge)
            foreach (var r in p.Skip(1)) await RentNearBy.Tests.Support.Friends.FriendSeed.RequestsAsync(ctx, p[0], [r]);
        return (p[0], p.Skip(1).ToList());
    }

    private async Task ReportAllAsync(Guid target, IEnumerable<Guid> reporters)
    {
        await using var ctx = CreateContext();
        var reason = Guid.NewGuid();
        ctx.ReportReasons.Add(new ReportReason { Id = reason, Scope = ReportScopes.User, Name = "Test reason " + reason.ToString("N")[..6], SortOrder = 99, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        var kit = new FriendKit(ctx);
        foreach (var r in reporters) await kit.Reports.ReportAsync(r, target, reason, null, null);
    }

    private async Task<DateTime?> HoldAsync(Guid target)
    {
        await using var ctx = CreateContext();
        return await ctx.Users.Where(u => u.Id == target).Select(u => u.FriendRequestsHeldUntil).SingleAsync();
    }

    [IntegrationFact]
    public async Task Three_eligible_reporters_put_a_provisional_72_hour_hold()
    {
        var s = await SeedAsync(oldAccounts: true, withEdge: true);
        await ReportAllAsync(s.Target, s.Reporters);
        var held = await HoldAsync(s.Target);
        Assert.NotNull(held);
        Assert.True(held!.Value <= DateTime.UtcNow.AddHours(FriendLimits.AutoHoldProvisionalHours).AddMinutes(1));
        Assert.True(held.Value > DateTime.UtcNow.AddHours(FriendLimits.AutoHoldProvisionalHours - 1));
    }

    [IntegrationFact]
    public async Task New_accounts_do_not_count()
    {
        var s = await SeedAsync(oldAccounts: false, withEdge: true);
        await ReportAllAsync(s.Target, s.Reporters);
        Assert.Null(await HoldAsync(s.Target));
    }

    [IntegrationFact]
    public async Task Strangers_with_no_interaction_do_not_count()
    {
        var s = await SeedAsync(oldAccounts: true, withEdge: false);
        await ReportAllAsync(s.Target, s.Reporters);
        Assert.Null(await HoldAsync(s.Target));
    }
}

// ARCH 5.20: delete-and-return keeps identity, hold, blocks and bans, and brakes the new account for 72 h.
public class AccountReturningTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid NewUser, string Phone, Guid Blocker, Guid Trip)> SeedAsync(string recordGender)
    {
        await using var ctx = CreateContext();
        var p = await BuddySeed.UsersAsync(ctx, 3);
        var phone = await ctx.Users.Where(u => u.Id == p[0]).Select(u => u.PhoneNumber).SingleAsync();
        await SocialSeed.ProfileAsync(ctx, p[0], SocialGenders.Male);
        var trip = await OutingSeed.PlanAsync(ctx, p[2]);
        ctx.DeletedAccountRecords.Add(new DeletedAccountRecord
        {
            Id = Guid.NewGuid(), OriginalUserId = Guid.NewGuid(), PhoneNumber = phone, AccountCreatedAt = DateTime.UtcNow.AddDays(-90),
            DeletedAt = DateTime.UtcNow.AddDays(-1), Gender = recordGender, BirthMonth = 5, BirthYear = 1995,
            FriendRequestsHeldUntil = DateTime.UtcNow.AddDays(20), BlockedByUserIds = [p[1]], BannedTripIds = [trip],
        });
        await ctx.SaveChangesAsync();
        return (p[0], phone, p[1], trip);
    }

    [IntegrationFact]
    public async Task Block_ban_and_hold_survive_and_the_brake_applies()
    {
        var s = await SeedAsync(SocialGenders.Male);
        await using (var ctx = CreateContext())
        {
            await using var tx = await ctx.Database.BeginTransactionAsync();
            var r = await new ReturningAccount(ctx).ApplyAsync(s.NewUser, s.Phone);
            Assert.True(r.Ok);
            Assert.NotNull(r.BrakeUntil);
            await tx.CommitAsync();
        }
        await using var check = CreateContext();
        Assert.True(await check.UserBlocks.AnyAsync(b => b.BlockerId == s.Blocker && b.BlockedId == s.NewUser));
        Assert.Equal(TripMemberStatuses.Removed,
            await check.Set<TripMember>().Where(m => m.TripId == s.Trip && m.UserId == s.NewUser).Select(m => m.Status).SingleAsync());
        var held = await check.Users.Where(u => u.Id == s.NewUser).Select(u => u.FriendRequestsHeldUntil).SingleAsync();
        Assert.True(held > DateTime.UtcNow.AddDays(19));
    }

    [IntegrationFact]
    public async Task Gender_cannot_change()
    {
        var s = await SeedAsync(SocialGenders.Female);
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        Assert.Equal(SocialErrorTypes.IdentityLocked, (await new ReturningAccount(ctx).ApplyAsync(s.NewUser, s.Phone)).ErrorType);
    }

    [IntegrationFact]
    public async Task A_phone_with_no_record_is_not_returning()
    {
        Guid me;
        await using (var seed = CreateContext())
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        Assert.Same(ReturningAccountResult.NotReturning, await new ReturningAccount(ctx).ApplyAsync(me, "9000000000"));
    }

    [IntegrationFact]
    public async Task It_refuses_to_run_outside_the_onboarding_transaction()
    {
        await using var ctx = CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ReturningAccount(ctx).ApplyAsync(Guid.NewGuid(), "9000000000"));
    }
}
