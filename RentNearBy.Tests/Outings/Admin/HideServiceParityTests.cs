using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.AdminOps;

// The moved admin hide keeps what the old removal did (Waiting requests end, join notices deleted) and adds the new effects:
// HiddenByAdminAt, pending invites cancelled, room read-only, PlanHidden to members, audit row in the same transaction; a
// repeat changes nothing; unhide reverses the flag; a tombstone is not found. Needs RENTNEARBY_TEST_DB.
public class HideServiceParityTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed record Seeded(Guid Trip, Guid Owner, Guid Member, Guid Requester, Guid Invitee, Guid Request);

    private async Task<Seeded> SeedAsync()
    {
        await using var ctx = CreateContext();
        var u = await BuddySeed.UsersAsync(ctx, 4);
        var trip = await FeedKit.PlanAsync(ctx, u[0], FeedKit.NewCity());
        await BuddySeed.MembersAsync(ctx, trip, u[0], [u[1]]);
        await BuddySeed.MembersAsync(ctx, trip, u[0], [u[3]], TripMemberStatuses.Invited);
        var request = await OutingSeed.JoinRequestAsync(ctx, trip, u[0], u[2]);
        await BuddySeed.NoticesAsync(ctx, u[0], [(NoticeKinds.JoinRequest, trip)]);
        return new Seeded(trip, u[0], u[1], u[2], u[3], request);
    }

    [IntegrationFact]
    public async Task Hide_closes_waiting_requests_and_deletes_join_notices_like_the_old_removal()
    {
        var s = await SeedAsync();
        await using (var ctx = CreateContext())
        {
            var outcome = await AdminKit.Hides(ctx).HideAsync(s.Trip, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, s.Trip, "Spam plan"));
            Assert.True(outcome.Found);
            Assert.True(outcome.Changed);
        }
        await using var read = CreateContext();
        var request = await read.Set<TripJoinRequest>().SingleAsync(r => r.Id == s.Request);
        Assert.NotEqual(JoinRequestStatuses.Waiting, request.Status);
        Assert.NotNull(request.EndedAt);
        Assert.False(await read.Set<UserNotice>().AnyAsync(n => n.TripId == s.Trip && n.Kind == NoticeKinds.JoinRequest));
    }

    [IntegrationFact]
    public async Task Hide_sets_the_flag_cancels_invites_tells_members_and_writes_the_audit_row()
    {
        var s = await SeedAsync();
        var chat = new AdminKit.RecordingGroupChat();
        await using (var ctx = CreateContext())
            await AdminKit.Hides(ctx, chat).HideAsync(s.Trip, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, s.Trip, "Spam plan"));

        await using var read = CreateContext();
        Assert.NotNull((await read.Trips.SingleAsync(t => t.Id == s.Trip)).HiddenByAdminAt);
        Assert.Equal(TripMemberStatuses.Cancelled, (await read.Set<TripMember>().SingleAsync(m => m.TripId == s.Trip && m.UserId == s.Invitee)).Status);
        Assert.Equal(TripMemberStatuses.Joined, (await read.Set<TripMember>().SingleAsync(m => m.TripId == s.Trip && m.UserId == s.Member)).Status);
        Assert.True(await read.Set<UserNotice>().AnyAsync(n => n.TripId == s.Trip && n.UserId == s.Member && n.Kind == NoticeKinds.PlanHidden));
        Assert.Equal(new[] { (s.Trip, true) }, chat.Hidden);
        var audit = await read.Set<AdminAuditLog>().Where(a => a.TargetId == s.Trip).ToListAsync();
        Assert.Single(audit);
        Assert.Equal(AdminAuditActions.OutingHide, audit[0].Action);
        Assert.Equal(AdminAuditActions.TargetTrip, audit[0].TargetType);
        Assert.Equal("Spam plan", audit[0].Reason);
    }

    [IntegrationFact]
    public async Task A_repeat_changes_nothing_and_writes_no_second_audit_row()
    {
        var s = await SeedAsync();
        await using (var ctx = CreateContext())
            await AdminKit.Hides(ctx).HideAsync(s.Trip, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, s.Trip, "Spam plan"));
        await using (var again = CreateContext())
        {
            var outcome = await AdminKit.Hides(again).HideAsync(s.Trip, AdminKit.Audit(again, AdminAuditActions.OutingHide, s.Trip, "Spam plan"));
            Assert.True(outcome.Found);
            Assert.False(outcome.Changed);
        }
        await using var read = CreateContext();
        Assert.Equal(1, await read.Set<AdminAuditLog>().CountAsync(a => a.TargetId == s.Trip));
    }

    [IntegrationFact]
    public async Task Unhide_clears_the_flag_and_reopens_the_room()
    {
        var s = await SeedAsync();
        var chat = new AdminKit.RecordingGroupChat();
        await using (var ctx = CreateContext())
            await AdminKit.Hides(ctx, chat).HideAsync(s.Trip, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, s.Trip, "Spam plan"));
        await using (var ctx = CreateContext())
            Assert.True((await AdminKit.Hides(ctx, chat).UnhideAsync(s.Trip, AdminKit.Audit(ctx, AdminAuditActions.OutingUnhide, s.Trip, "Checked again"))).Changed);
        await using var read = CreateContext();
        Assert.Null((await read.Trips.SingleAsync(t => t.Id == s.Trip)).HiddenByAdminAt);
        Assert.Equal(new[] { (s.Trip, true), (s.Trip, false) }, chat.Hidden);
        Assert.Equal(2, await read.Set<AdminAuditLog>().CountAsync(a => a.TargetId == s.Trip));
    }

    [IntegrationFact]
    public async Task Unknown_or_deleted_outing_is_not_found()
    {
        await using var ctx = CreateContext();
        var missing = Guid.NewGuid();
        Assert.False((await AdminKit.Hides(ctx).HideAsync(missing, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, missing, "Spam plan"))).Found);
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var tomb = TripBuilder.Plan(owner, DateTime.UtcNow).Tombstone(DateTime.UtcNow).Build();
        ctx.Trips.Add(tomb);
        await ctx.SaveChangesAsync();
        Assert.False((await AdminKit.Hides(ctx).HideAsync(tomb.Id, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, tomb.Id, "Spam plan"))).Found);
    }

    // VR3-03: a join request and an owner invite commit while the hide waits on the trip row; the hide still closes both.
    [IntegrationFact]
    public async Task A_request_and_an_invite_committed_while_the_hide_waits_on_the_trip_row_are_closed_too()
    {
        var s = await SeedAsync();
        List<Guid> late;
        await using (var seed = CreateContext()) late = await BuddySeed.UsersAsync(seed, 2);

        await using var holder = CreateContext();
        var held = await holder.Database.BeginTransactionAsync();
        var holderPid = (await holder.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").ToListAsync()).Single();
        await holder.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Trips" WHERE "Id" = {s.Trip} FOR NO KEY UPDATE""");
        var request = await OutingSeed.JoinRequestAsync(holder, s.Trip, s.Owner, late[0]);
        await BuddySeed.MembersAsync(holder, s.Trip, s.Owner, [late[1]], TripMemberStatuses.Invited);

        await using var ctx = CreateContext();
        var hide = AdminKit.Hides(ctx).HideAsync(s.Trip, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, s.Trip, "Spam plan"));
        Assert.True(await BlockedByAsync(holderPid), "the hide never waited on the held trip row");
        await held.CommitAsync();
        await held.DisposeAsync();

        Assert.True((await hide).Changed);
        await using var read = CreateContext();
        var row = await read.Set<TripJoinRequest>().SingleAsync(r => r.Id == request);
        Assert.Equal(JoinRequestStatuses.Closed, row.Status);
        Assert.NotNull(row.EndedAt);
        Assert.Equal(TripMemberStatuses.Cancelled, (await read.Set<TripMember>().SingleAsync(m => m.TripId == s.Trip && m.UserId == late[1])).Status);
        Assert.Equal(0, await read.Set<TripJoinRequest>().CountAsync(r => r.TripId == s.Trip && r.Status == JoinRequestStatuses.Waiting));
        Assert.Equal(0, await read.Set<TripMember>().CountAsync(m => m.TripId == s.Trip && m.Status == TripMemberStatuses.Invited));
        Assert.Equal(1, await read.Set<AdminAuditLog>().CountAsync(a => a.TargetId == s.Trip));
    }

    private async Task<bool> BlockedByAsync(int holderPid)
    {
        for (var i = 0; i < 100; i++)
        {
            await using var probe = CreateContext();
            var waiting = (await probe.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid))",
                new Npgsql.NpgsqlParameter("pid", holderPid)).ToListAsync()).Single();
            if (waiting > 0) return true;
            await Task.Delay(10);
        }
        return false;
    }

    [IntegrationFact]
    public async Task A_failing_audit_rolls_the_hide_back()
    {
        var s = await SeedAsync();
        await using (var ctx = CreateContext())
            await Assert.ThrowsAnyAsync<Exception>(() => AdminKit.Hides(ctx).HideAsync(s.Trip, _ => throw new InvalidOperationException("audit down")));
        await using var read = CreateContext();
        Assert.Null((await read.Trips.SingleAsync(t => t.Id == s.Trip)).HiddenByAdminAt);
        Assert.Equal(JoinRequestStatuses.Waiting, (await read.Set<TripJoinRequest>().SingleAsync(r => r.Id == s.Request)).Status);
    }
}
