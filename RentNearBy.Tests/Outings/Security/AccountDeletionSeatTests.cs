using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Security;

// VR1-01: a Joined member deletes his account. Before the Users cascade removes his rows, every outing he is in gets its seat
// back through IOutingSeats, his chat member row ends with a "left" line, his invites and Waiting requests close.
// VR1-12: the owner arm is set-based: the statement count does not grow with the number of owned outings.
public class AccountMemberDeletionTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class Counts
    {
        public int Value { get; set; }
    }

    [IntegrationFact]
    public async Task A_joined_member_who_deletes_his_account_gives_every_seat_back_and_the_owner_can_delete()
    {
        Guid owner, member, other, alone, shared, invitedTo, askedOn, request;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 3);
            foreach (var id in p) await SocialSeed.ProfileAsync(seed, id);
            (owner, member, other) = (p[0], p[1], p[2]);
            alone = await OutingSeed.PlanAsync(seed, owner);
            shared = await OutingSeed.PlanAsync(seed, owner);
            invitedTo = await OutingSeed.PlanAsync(seed, owner);
            askedOn = await OutingSeed.PlanAsync(seed, owner);
            await BuddySeed.MembersAsync(seed, alone, owner, [member]);
            await BuddySeed.MembersAsync(seed, shared, owner, [member, other]);
            await BuddySeed.MembersAsync(seed, invitedTo, owner, [member], TripMemberStatuses.Invited);
            request = await OutingSeed.JoinRequestAsync(seed, askedOn, owner, member);
            var chat = SocialTestSeams.GroupChat(seed, SocialTestSeams.AfterCommit(seed));
            foreach (var trip in new[] { alone, shared })
            {
                await chat.OnOutingCreatedAsync(trip, owner);
                await chat.OnMemberJoinedAsync(trip, member);
            }
        }

        var realtime = new RecordingSocialRealtime();
        await using (var ctx = CreateContext())
        {
            var ac = SocialTestSeams.AfterCommit(ctx, realtime);
            var participant = new OutingDeletionParticipant(ctx, new NoticeWriter(ctx), SocialTestSeams.GroupChat(ctx, ac), new OutingNotices(ctx),
                new OutingSeats(ctx), ac);
            await using var tx = await ctx.Database.BeginTransactionAsync();
            await new SocialDeletionParticipant(ctx).OnDeletingAsync(member);
            await participant.OnDeletingAsync(member);

            Assert.Equal(TripMemberStatuses.Left,
                await ctx.Set<TripMember>().Where(m => m.TripId == alone && m.UserId == member).Select(m => m.Status).SingleAsync());
            Assert.Equal(TripMemberStatuses.Cancelled,
                await ctx.Set<TripMember>().Where(m => m.TripId == invitedTo && m.UserId == member).Select(m => m.Status).SingleAsync());
            Assert.Equal(JoinRequestStatuses.Cancelled,
                await ctx.Set<TripJoinRequest>().Where(r => r.Id == request).Select(r => r.Status).SingleAsync());

            await ctx.Users.Where(u => u.Id == member).ExecuteDeleteAsync();
            await tx.CommitAsync();
            await participant.AfterCommitAsync(member);
        }

        await using var check = CreateContext();
        foreach (var (trip, joined) in new[] { (alone, 0), (shared, 1) })
        {
            var count = await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync();
            Assert.Equal(joined, await OutingSeed.JoinedCountAsync(check, trip));
            Assert.Equal(joined, count);
        }
        Assert.Null(PostLockRules.DeleteRefusal(await check.Trips.Where(t => t.Id == alone).Select(t => (int)t.MemberCount).SingleAsync()));
        Assert.False(await check.Set<TripMember>().AnyAsync(m => m.UserId == member));
        var lines = (await check.Database.SqlQuery<Counts>($"""
            SELECT count(*)::int AS "Value" FROM "ChatMessages" cm JOIN "ChatRooms" r ON r."Id" = cm."RoomId"
            WHERE r."TripId" IN ({alone}, {shared}) AND cm."SystemKind" = {ChatSystemKinds.Left}
            """).ToListAsync())[0].Value;
        Assert.Equal(2, lines);
        Assert.Contains(realtime.Sent, e => e.UserId == other);
    }

    [IntegrationFact]
    public async Task The_seat_goes_back_only_for_a_row_that_is_still_joined()
    {
        Guid owner, member, trip;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 2);
            (owner, member) = (p[0], p[1]);
            trip = await OutingSeed.PlanAsync(seed, owner);
            await BuddySeed.MembersAsync(seed, trip, owner, [member], TripMemberStatuses.Left);
        }
        var seats = new RecordingSeats();
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await new OutingDeletionParticipant(ctx, new RecordingNoticeWriter(), new RecordingGroupChat(), new RecordingOutingNotices(), seats)
            .OnDeletingAsync(member);
        Assert.Empty(seats.GivenBack);
    }

    private async Task<int> OwnerDeletionStatementsAsync(int outings)
    {
        Guid owner;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 2);
            owner = p[0];
            var chat = SocialTestSeams.GroupChat(seed, SocialTestSeams.AfterCommit(seed));
            for (var i = 0; i < outings; i++)
            {
                var trip = await OutingSeed.PlanAsync(seed, owner);
                await BuddySeed.MembersAsync(seed, trip, owner, [p[1]]);
                await chat.OnOutingCreatedAsync(trip, owner);
                await chat.OnMemberJoinedAsync(trip, p[1]);
            }
        }
        await using var ctx = Db.CreateCountingContext(out var counter);
        var ac = SocialTestSeams.AfterCommit(ctx);
        await using var tx = await ctx.Database.BeginTransactionAsync();
        counter.Reset();
        await new OutingDeletionParticipant(ctx, new RecordingNoticeWriter(), SocialTestSeams.GroupChat(ctx, ac), new OutingNotices(ctx),
            new OutingSeats(ctx), ac).OnDeletingAsync(owner);
        var statements = counter.Count;
        await tx.CommitAsync();
        await using var check = CreateContext();
        Assert.Equal(outings, await check.Trips.CountAsync(t => t.OwnerUserId == owner && t.State == OutingStates.Deleted && t.MemberCount == 0));
        return statements;
    }

    [IntegrationFact]
    public async Task Owner_deletion_runs_the_same_number_of_statements_for_one_outing_and_for_many()
        => Assert.Equal(await OwnerDeletionStatementsAsync(1), await OwnerDeletionStatementsAsync(6));

    [Fact]
    public void The_room_close_and_the_notice_neutralise_are_one_set_based_call_each()
    {
        var src = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Outings", "OutingDeletionParticipant.cs"));
        Assert.DoesNotContain("foreach (var tripId", src);
        Assert.Contains("OnOutingsDeletedAsync(owned", src);
        Assert.Contains("NeutraliseEachAsync(null, owned", src);
        Assert.Contains("GiveBackEachAsync(", src);
    }
}

// SEC-7: a block-remove of a member who came with the link rotates the invite code in the same transaction.
public class AccountBlockLinkRotateTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid Before, Guid After)> BlockMemberAsync(string joinedVia, bool memberBlocksOwner = false)
    {
        Guid owner, member, trip;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 2);
            (owner, member) = (p[0], p[1]);
            trip = await OutingSeed.PlanAsync(seed, owner, OutingVisibilities.InviteOnly);
            await BuddySeed.MembersAsync(seed, trip, owner, [member]);
            await seed.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == member)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.JoinedVia, joinedVia));
        }
        await using var ctx = CreateContext();
        var before = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
        await using (var tx = await ctx.Database.BeginTransactionAsync())
        {
            var (blocker, blocked) = memberBlocksOwner ? (member, owner) : (owner, member);
            await new OutingBlockParticipant(ctx, new OutingSeats(ctx), new RecordingGroupChat(), new RecordingOutingNotices()).OnBlockedAsync(blocker, blocked);
            await tx.CommitAsync();
        }
        Assert.Equal(0, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        return (before, await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync());
    }

    [IntegrationFact]
    public async Task Owner_blocks_a_link_member_and_the_code_he_holds_is_dead()
    {
        var (before, after) = await BlockMemberAsync(TripJoinedVia.Link);
        Assert.NotEqual(before, after);
    }

    [IntegrationFact]
    public async Task An_invited_member_or_a_member_who_blocks_the_owner_does_not_rotate_the_code()
    {
        var invited = await BlockMemberAsync(TripJoinedVia.Invite);
        Assert.Equal(invited.Before, invited.After);
        var leaves = await BlockMemberAsync(TripJoinedVia.Link, memberBlocksOwner: true);
        Assert.Equal(leaves.Before, leaves.After);
    }
}

// SEC-4: delete-and-return keeps the gender review and the creates of the last 24 h.
public class AccountReturningCarryTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class Creates
    {
        public int Used { get; set; }
        public DateTime? Oldest { get; set; }
    }

    private async Task<Creates> CreatesAsync(Guid me)
    {
        await using var ctx = CreateContext();
        return (await ctx.Database.SqlQueryRaw<Creates>(OutingService.CreatesSql, SocialSql.Uuid("me", me), SocialSql.Text("kind", OutingKinds.Plan))
            .ToListAsync())[0];
    }

    private async Task<(Guid User, string Phone)> ReturnedAsync(DateTime deletedAt, short creates, DateTime? review)
    {
        await using var ctx = CreateContext();
        var me = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var phone = await ctx.Users.Where(u => u.Id == me).Select(u => u.PhoneNumber).SingleAsync();
        await SocialSeed.ProfileAsync(ctx, me, SocialGenders.Female);
        ctx.DeletedAccountRecords.Add(new DeletedAccountRecord
        {
            Id = Guid.NewGuid(), OriginalUserId = Guid.NewGuid(), PhoneNumber = phone, AccountCreatedAt = DateTime.UtcNow.AddDays(-90),
            DeletedAt = deletedAt, Gender = SocialGenders.Female, BirthMonth = 5, BirthYear = 1995, GenderReviewAt = review, CreatesLast24h = creates,
        });
        await ctx.SaveChangesAsync();
        return (me, phone);
    }

    [IntegrationFact]
    public async Task The_deletion_record_stores_the_gender_review_and_the_creates_of_the_last_24_hours()
    {
        Guid me;
        await using (var seed = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
            await SocialSeed.ProfileAsync(seed, me, SocialGenders.Female);
            await seed.Set<UserProfile>().Where(p => p.UserId == me).ExecuteUpdateAsync(s => s.SetProperty(p => p.GenderReviewAt, DateTime.UtcNow.AddDays(-2)));
            await OutingSeed.PlanAsync(seed, me);
            await OutingSeed.PlanAsync(seed, me);
        }
        await using var ctx = CreateContext();
        var carry = (await ctx.Database.SqlQueryRaw<AccountDeletionService.CarryOverRow>(AccountDeletionService.CarryOverSql, SocialSql.Uuid("user", me))
            .ToListAsync())[0];
        Assert.NotNull(carry.GenderReviewAt);
        Assert.Equal(2, carry.CreatesLast24h);
    }

    [IntegrationFact]
    public async Task A_gender_review_comes_back_with_the_returning_phone()
    {
        var reviewedAt = DateTime.UtcNow.AddDays(-3);
        var (me, phone) = await ReturnedAsync(DateTime.UtcNow.AddDays(-1), 0, reviewedAt);
        await using (var ctx = CreateContext())
        {
            await using var tx = await ctx.Database.BeginTransactionAsync();
            Assert.True((await new ReturningAccount(ctx).ApplyAsync(me, phone)).Ok);
            await tx.CommitAsync();
        }
        await using var check = CreateContext();
        var review = await check.Set<UserProfile>().Where(p => p.UserId == me).Select(p => p.GenderReviewAt).SingleAsync();
        Assert.NotNull(review);
        Assert.True(Math.Abs((review!.Value - reviewedAt).TotalSeconds) < 1);
    }

    [IntegrationFact]
    public async Task A_record_with_no_review_leaves_the_new_profile_clean()
    {
        var (me, phone) = await ReturnedAsync(DateTime.UtcNow.AddDays(-1), 0, null);
        await using (var ctx = CreateContext())
        {
            await using var tx = await ctx.Database.BeginTransactionAsync();
            await new ReturningAccount(ctx).ApplyAsync(me, phone);
            await tx.CommitAsync();
        }
        await using var check = CreateContext();
        Assert.Null(await check.Set<UserProfile>().Where(p => p.UserId == me).Select(p => p.GenderReviewAt).SingleAsync());
    }

    // SEC2-1: delete, sign up again with no profile block, delete at once. The second record is written from CarryOverSql
    // and must hold what the first one held, so the third signup is still locked, reviewed, held, blocked and banned.
    [IntegrationFact]
    public async Task Two_deletions_with_no_profile_in_between_keep_identity_review_hold_blockers_and_bans()
    {
        Guid me, blocker, trip;
        string phone;
        var reviewedAt = DateTime.UtcNow.AddDays(-5);
        var heldUntil = DateTime.UtcNow.AddDays(10);
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 3);
            (me, blocker) = (p[0], p[1]);
            phone = await seed.Users.Where(u => u.Id == me).Select(u => u.PhoneNumber).SingleAsync();
            trip = await OutingSeed.PlanAsync(seed, p[2]);
            seed.DeletedAccountRecords.Add(new DeletedAccountRecord
            {
                Id = Guid.NewGuid(), OriginalUserId = Guid.NewGuid(), PhoneNumber = phone, AccountCreatedAt = DateTime.UtcNow.AddDays(-90),
                DeletedAt = DateTime.UtcNow.AddDays(-2), Gender = SocialGenders.Male, BirthMonth = 5, BirthYear = 1995,
                GenderReviewAt = reviewedAt, FriendRequestsHeldUntil = heldUntil, BlockedByUserIds = [blocker], BannedTripIds = [trip],
            });
            await seed.SaveChangesAsync();
        }

        // Second deletion: the account has no profile row.
        await using (var ctx = CreateContext())
        {
            var carry = (await ctx.Database.SqlQueryRaw<AccountDeletionService.CarryOverRow>(AccountDeletionService.CarryOverSql, SocialSql.Uuid("user", me))
                .ToListAsync())[0];
            Assert.Equal(SocialGenders.Male, carry.Gender);
            Assert.Equal((short)5, carry.BirthMonth);
            Assert.Equal((short)1995, carry.BirthYear);
            Assert.True(Math.Abs((carry.GenderReviewAt!.Value - reviewedAt).TotalSeconds) < 1);
            Assert.Equal(new[] { blocker }, carry.BlockedBy);
            Assert.Equal(new[] { trip }, carry.BannedFrom);
            var hold = AccountDeletionService.CarriedHold(null, carry.PreviousHeldUntil, DateTime.UtcNow);
            Assert.True(Math.Abs((hold!.Value - heldUntil).TotalSeconds) < 1);
            ctx.DeletedAccountRecords.Add(new DeletedAccountRecord
            {
                Id = Guid.NewGuid(), OriginalUserId = me, PhoneNumber = phone, AccountCreatedAt = DateTime.UtcNow.AddHours(-2),
                DeletedAt = DateTime.UtcNow.AddHours(-1), Gender = carry.Gender, BirthMonth = carry.BirthMonth, BirthYear = carry.BirthYear,
                GenderReviewAt = DateTime.SpecifyKind(carry.GenderReviewAt.Value, DateTimeKind.Utc), FriendRequestsHeldUntil = hold,
                BlockedByUserIds = carry.BlockedBy, BannedTripIds = carry.BannedFrom,
            });
            await ctx.SaveChangesAsync();
        }

        // Third signup with the other gender: refused.
        await using (var ctx = CreateContext())
            await SocialSeed.ProfileAsync(ctx, me, SocialGenders.Female);
        await using (var ctx = CreateContext())
        {
            await using var tx = await ctx.Database.BeginTransactionAsync();
            Assert.Equal(SocialErrorTypes.IdentityLocked, (await new ReturningAccount(ctx).ApplyAsync(me, phone)).ErrorType);
        }

        // Third signup with the same identity: everything is back.
        await using (var ctx = CreateContext())
        {
            await ctx.Set<UserProfile>().Where(x => x.UserId == me).ExecuteUpdateAsync(s => s.SetProperty(x => x.Gender, SocialGenders.Male));
            await using var tx = await ctx.Database.BeginTransactionAsync();
            Assert.True((await new ReturningAccount(ctx).ApplyAsync(me, phone)).Ok);
            await tx.CommitAsync();
        }
        await using var check = CreateContext();
        var review = await check.Set<UserProfile>().Where(x => x.UserId == me).Select(x => x.GenderReviewAt).SingleAsync();
        Assert.True(Math.Abs((review!.Value - reviewedAt).TotalSeconds) < 1);
        Assert.True(await check.UserBlocks.AnyAsync(b => b.BlockerId == blocker && b.BlockedId == me));
        Assert.Equal(TripMemberStatuses.Removed,
            await check.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == me).Select(m => m.Status).SingleAsync());
        Assert.True(await check.Users.Where(u => u.Id == me).Select(u => u.FriendRequestsHeldUntil).SingleAsync() > DateTime.UtcNow.AddDays(9));
    }

    // An account that has a profile ran ReturningAccount at onboarding: its own facts go in the record, never the old record's.
    [IntegrationFact]
    public async Task An_account_with_a_profile_writes_its_own_facts_and_reads_no_previous_record()
    {
        Guid me;
        await using (var seed = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
            var phone = await seed.Users.Where(u => u.Id == me).Select(u => u.PhoneNumber).SingleAsync();
            await SocialSeed.ProfileAsync(seed, me, SocialGenders.Female);
            seed.DeletedAccountRecords.Add(new DeletedAccountRecord
            {
                Id = Guid.NewGuid(), OriginalUserId = Guid.NewGuid(), PhoneNumber = phone, AccountCreatedAt = DateTime.UtcNow.AddDays(-90),
                DeletedAt = DateTime.UtcNow.AddDays(-2), Gender = SocialGenders.Male, BirthMonth = 1, BirthYear = 1990,
                GenderReviewAt = DateTime.UtcNow.AddDays(-5), FriendRequestsHeldUntil = DateTime.UtcNow.AddDays(10), BlockedByUserIds = [Guid.NewGuid()],
            });
            await seed.SaveChangesAsync();
        }
        await using var ctx = CreateContext();
        var carry = (await ctx.Database.SqlQueryRaw<AccountDeletionService.CarryOverRow>(AccountDeletionService.CarryOverSql, SocialSql.Uuid("user", me))
            .ToListAsync())[0];
        Assert.Equal(SocialGenders.Female, carry.Gender);
        Assert.Null(carry.GenderReviewAt);
        Assert.Null(carry.PreviousHeldUntil);
        Assert.Empty(carry.BlockedBy);
    }

    // Deleted before any profile (owners and drivers may never have one): the identity typed at creation is what is kept.
    [IntegrationFact]
    public async Task An_account_with_no_profile_and_no_previous_record_keeps_its_own_identity()
    {
        Guid me;
        await using (var seed = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
            await seed.Users.Where(u => u.Id == me).ExecuteUpdateAsync(s => s.SetProperty(u => u.Gender, SocialGenders.Male)
                .SetProperty(u => u.BirthMonth, (short?)5).SetProperty(u => u.BirthYear, (short?)1995));
        }
        await using var ctx = CreateContext();
        var carry = (await ctx.Database.SqlQueryRaw<AccountDeletionService.CarryOverRow>(AccountDeletionService.CarryOverSql, SocialSql.Uuid("user", me))
            .ToListAsync())[0];
        Assert.Equal(SocialGenders.Male, carry.Gender);
        Assert.Equal((short)5, carry.BirthMonth);
        Assert.Equal((short)1995, carry.BirthYear);
    }

    [Fact]
    public void The_carried_hold_is_the_later_one_and_only_while_it_runs()
    {
        var now = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        Assert.Null(AccountDeletionService.CarriedHold(null, null, now));
        Assert.Null(AccountDeletionService.CarriedHold(now.AddDays(-1), now.AddHours(-1), now));
        Assert.Equal(now.AddDays(3), AccountDeletionService.CarriedHold(now.AddDays(1), now.AddDays(3), now));
        Assert.Equal(now.AddDays(3), AccountDeletionService.CarriedHold(now.AddDays(3), null, now));
        Assert.Equal(now.AddDays(2), AccountDeletionService.CarriedHold(null, now.AddDays(2), now));
    }

    [IntegrationFact]
    public async Task The_creates_before_the_deletion_count_against_the_cap_until_24_hours_after_it()
    {
        var deletedAt = DateTime.UtcNow.AddHours(-1);
        var (me, _) = await ReturnedAsync(deletedAt, OutingLimits.CreatesPerDay, null);
        var carried = await CreatesAsync(me);
        Assert.Equal(OutingLimits.CreatesPerDay, carried.Used);
        Assert.NotNull(carried.Oldest);
        Assert.True(Math.Abs((DateTime.SpecifyKind(carried.Oldest!.Value, DateTimeKind.Utc) - deletedAt).TotalSeconds) < 1);

        await using (var ctx = CreateContext())
            await OutingSeed.PlanAsync(ctx, me);
        Assert.Equal(OutingLimits.CreatesPerDay + 1, (await CreatesAsync(me)).Used);
    }

    [IntegrationFact]
    public async Task A_deletion_older_than_24_hours_carries_nothing()
    {
        var (me, _) = await ReturnedAsync(DateTime.UtcNow.AddHours(-25), OutingLimits.CreatesPerDay, null);
        Assert.Equal(0, (await CreatesAsync(me)).Used);
    }
}
