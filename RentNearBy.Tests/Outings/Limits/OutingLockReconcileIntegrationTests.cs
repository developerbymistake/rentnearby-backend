using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Limits;

// The lock state machine on a real database, for plans AND events (04 section 11 rows 13, 14, 29, 30, 33, 34, 37-40, 43, 50
// and the R-S14 rows): newest 4 / 2 stay open, women-only locks, sticky, bounded unlock, idempotent, drift repair.
// Needs RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN on the build machine.
public class OutingLockReconcileIntegrationTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private static int FreeOf(string kind) => kind == E ? 2 : 4;

    private async Task<int> WaitingAsync(Guid trip)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<TripJoinRequest>().CountAsync(r => r.TripId == trip && r.Status == JoinRequestStatuses.Waiting);
    }

    private async Task<UserNotice?> LockNoticeAsync(Guid user)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<UserNotice>().AsNoTracking().FirstOrDefaultAsync(n => n.UserId == user && n.Kind == NoticeKinds.PlanLimitsChanged);
    }

    // Row 13: while Plus runs (cancelled too) nothing locks.
    [IntegrationFact]
    public async Task While_entitled_nothing_locks()
    {
        var me = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(me, PlayStates.Canceled);
        await BuyPlusAsync(me, playSubscriptionId: sub, playState: PlayStates.Canceled, autoRenew: false, endsInDays: 7);
        await SeedAsync(me, P, 7);
        Assert.Equal(0, await ExpireEffectsAsync(me));
        Assert.Equal((7, 0), await CountAsync(me, P));
        Assert.Equal(OwnerPlanCardStates.Cancelled, (await LimitsAsync(me)).PlanState);
    }

    // Row 14.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Expiry_keeps_the_newest_open_locks_the_rest_and_closes_their_waiting_requests(string kind)
    {
        var me = await SeekerAsync();
        var guest = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        var ids = await SeedAsync(me, kind, FreeOf(kind) + 2);
        await using (var ctx = CreateContext())
        {
            await OutingSeed.JoinRequestAsync(ctx, ids[0], me, guest);
            await OutingSeed.JoinRequestAsync(ctx, ids[^1], me, guest);
        }

        await SetPlanAsync(row, UserPlanStatuses.Expired);
        Assert.Equal(2, await ExpireEffectsAsync(me));

        var state = (await StateAsync(me)).Where(r => r.Kind == kind).ToList();
        Assert.Equal(ids.Take(2).OrderBy(x => x), state.Where(r => r.Locked).Select(r => r.Id).OrderBy(x => x));
        Assert.Equal(ids.Skip(2).OrderBy(x => x), state.Where(r => !r.Locked).Select(r => r.Id).OrderBy(x => x));
        Assert.Equal(0, await WaitingAsync(ids[0]));
        Assert.Equal(1, await WaitingAsync(ids[^1]));
        await using (var ctx = CreateContext())
        {
            var closed = await ctx.Set<TripJoinRequest>().AsNoTracking().SingleAsync(r => r.TripId == ids[0]);
            Assert.Equal(JoinRequestStatuses.Closed, closed.Status);
            Assert.NotNull(closed.EndedAt);
        }
        var notice = await LockNoticeAsync(me);
        Assert.Equal(2, notice!.Amount);
    }

    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Women_only_locks_at_expiry_even_inside_the_free_limit(string kind)
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        var women = await SeedAsync(me, kind, 1, JoinGenders.Women, ageMinutes: 30);
        var plain = await SeedAsync(me, kind, 1);
        await SetPlanAsync(row, UserPlanStatuses.Expired);
        await ExpireEffectsAsync(me);

        var state = await StateAsync(me);
        Assert.True(state.Single(r => r.Id == women[0]).Locked);
        Assert.False(state.Single(r => r.Id == plain[0]).Locked);
    }

    // Row 43.
    [IntegrationFact]
    public async Task A_second_run_writes_nothing()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, P, 7);
        await SeedAsync(me, E, 4);
        await SetPlanAsync(row, UserPlanStatuses.Expired);
        Assert.Equal(5, await ExpireEffectsAsync(me));
        var before = await StateAsync(me);
        Assert.Equal(0, await ExpireEffectsAsync(me));
        Assert.Equal(before, await StateAsync(me));

        await using var ctx = CreateContext();
        Assert.False(await Build(ctx).Reconcile.EnsureChangedAsync(me));
    }

    // Rows 29, 30: resubscribe or restore unlocks in the grant transaction; closed requests stay closed.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Resubscribe_unlocks_everything_that_fits_and_clears_the_notice(string kind)
    {
        var me = await SeekerAsync();
        var guest = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        var ids = await SeedAsync(me, kind, FreeOf(kind) + 2);
        await using (var ctx = CreateContext()) await OutingSeed.JoinRequestAsync(ctx, ids[0], me, guest);
        await SetPlanAsync(row, UserPlanStatuses.Expired);
        await ExpireEffectsAsync(me);
        Assert.NotNull(await LockNoticeAsync(me));

        await BuyPlusAsync(me);
        await GrantEffectsAsync(me);

        Assert.Equal((FreeOf(kind) + 2, 0), await CountAsync(me, kind));
        Assert.Equal(0, await WaitingAsync(ids[0]));
        Assert.Null(await LockNoticeAsync(me));
    }

    // R-S14: (10 women-only, expire, create 4, resubscribe) -> 10 open, 4 locked.
    [IntegrationFact]
    public async Task Bounded_unlock_plans_ten_women_only_then_four_free_gives_ten_open_four_locked()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        var women = await SeedAsync(me, P, 10, JoinGenders.Women);
        await SetPlanAsync(row, UserPlanStatuses.Expired);
        Assert.Equal(10, await ExpireEffectsAsync(me));
        Assert.Equal((0, 10), await CountAsync(me, P));

        for (var i = 0; i < 4; i++) Assert.Null(await CreateAsync(me, P));
        Assert.NotNull(await CreateAsync(me, P));
        Assert.Equal((4, 10), await CountAsync(me, P));

        await BuyPlusAsync(me);
        await GrantEffectsAsync(me);

        Assert.Equal((10, 4), await CountAsync(me, P));
        var state = await StateAsync(me);
        // The four OLDEST women-only plans stay locked (newest come back first).
        Assert.Equal(women.Take(4).OrderBy(x => x), state.Where(r => r.Locked).Select(r => r.Id).OrderBy(x => x));
        var limits = await LimitsAsync(me);
        Assert.Equal(OutingLockReasons.OverLimit, OutingLockRules.ReasonOf(limits.PlanState));
        Assert.Equal(4, (await LockNoticeAsync(me))!.Amount);

        // Delete one open plan: the slot is free for a create, the locked ones stay until the next plan event.
        await DeleteAsync(state.First(r => !r.Locked).Id);
        Assert.Equal((9, 4), await CountAsync(me, P));
    }

    // R-S14: (6 events, expire, create 2, resubscribe) -> 6 open, 2 locked.
    [IntegrationFact]
    public async Task Bounded_unlock_events_six_then_two_new_gives_six_open_two_locked()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        var first = await SeedAsync(me, E, 6);
        await SetPlanAsync(row, UserPlanStatuses.Expired);
        await ExpireEffectsAsync(me);
        Assert.Equal((2, 4), await CountAsync(me, E));

        foreach (var open in (await StateAsync(me)).Where(r => !r.Locked)) await DeleteAsync(open.Id);
        Assert.Null(await CreateAsync(me, E));
        Assert.Null(await CreateAsync(me, E));
        Assert.NotNull(await CreateAsync(me, E));
        // Two more locked ones from an older time.
        var older = await SeedAsync(me, E, 2, ageMinutes: 5000);
        await using (var ctx = CreateContext())
        {
            var at = DateTime.UtcNow;
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "LockedAt" = {at} WHERE "Id" = ANY({older.ToArray()})""");
        }
        Assert.Equal((2, 6), await CountAsync(me, E));

        await BuyPlusAsync(me);
        await GrantEffectsAsync(me);
        Assert.Equal((6, 2), await CountAsync(me, E));
        var locked = (await StateAsync(me)).Where(r => r.Locked).Select(r => r.Id).OrderBy(x => x);
        Assert.Equal(older.OrderBy(x => x), locked);
        Assert.DoesNotContain(first[0], locked);
    }

    // Row 33: a detach (admin revoke, role change) is an end: no shield.
    [IntegrationFact]
    public async Task Detached_subscription_locks_at_once()
    {
        var me = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(me, PlayStates.Active);
        var row = await BuyPlusAsync(me, playSubscriptionId: sub, playState: PlayStates.Active);
        await SeedAsync(me, P, 7);
        await SetSubscriptionAsync(sub, PlayStates.OnHold, PlayMappingStatuses.Detached);
        await SetPlanAsync(row, UserPlanStatuses.Cancelled);
        Assert.Equal(3, await ExpireEffectsAsync(me));
        Assert.Equal((4, 3), await CountAsync(me, P));
    }

    // Row 37.
    [IntegrationFact]
    public async Task Refund_or_revoke_locks_at_once()
    {
        var me = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(me, PlayStates.Active);
        var row = await BuyPlusAsync(me, playSubscriptionId: sub, playState: PlayStates.Active);
        await SeedAsync(me, E, 5);
        await SetSubscriptionAsync(sub, PlayStates.Expired);
        await SetPlanAsync(row, UserPlanStatuses.Cancelled, playState: PlayStates.Expired);
        Assert.Equal(3, await ExpireEffectsAsync(me));
    }

    // Row 38: an admin grant ends by the clock; the limits drop at EndsAt and the pass (or the first read) locks.
    [IntegrationFact]
    public async Task Admin_grant_past_its_end_is_free_and_locks_on_the_next_effects()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me, UserPlanSources.AdminGrant);
        await SeedAsync(me, P, 6);
        Assert.Equal(OwnerPlanCardStates.AdminGrant, (await LimitsAsync(me)).PlanState);

        await SetPlanAsync(row, UserPlanStatuses.Active, endsInDays: -1);
        Assert.Equal(4, (await LimitsAsync(me)).Plans);
        await SetPlanAsync(row, UserPlanStatuses.Expired);
        Assert.Equal(2, await ExpireEffectsAsync(me));
    }

    // Row 39: payment off unlocks everything that fits; payment on again locks again.
    [IntegrationFact]
    public async Task Payment_switch_off_unlocks_and_on_relocks()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, P, 7);
        await using (var ctx = CreateContext()) Assert.True(await Build(ctx).Reconcile.EnsureChangedAsync(me));
        Assert.Equal((4, 3), await CountAsync(me, P));

        await using (var ctx = CreateContext()) await Build(ctx, paymentOn: false).Reconcile.ReconcileAllAsync();
        Assert.Equal((7, 0), await CountAsync(me, P));

        await using (var ctx = CreateContext()) await Build(ctx).Reconcile.ReconcileAllAsync();
        Assert.Equal((4, 3), await CountAsync(me, P));
    }

    // Row 40: the admin lowers a Free value; one more locks for free users, Plus users are untouched.
    [IntegrationFact]
    public async Task Admin_lowers_the_free_limit_and_one_more_locks()
    {
        var free = await SeekerAsync();
        var plus = await SeekerAsync();
        await BuyPlusAsync(plus);
        await SeedAsync(free, P, 4);
        await SeedAsync(plus, P, 4);
        var catalog = Catalog(free: new() { [SeekerPlanKeys.Plans] = 3 });

        await using (var ctx = CreateContext()) await Build(ctx, catalog: catalog).Reconcile.ReconcileAllAsync();
        Assert.Equal((3, 1), await CountAsync(free, P));
        Assert.Equal((4, 0), await CountAsync(plus, P));

        // Raising it back never unlocks for a user who is not entitled (sticky).
        await using (var ctx = CreateContext()) await Build(ctx).Reconcile.ReconcileAllAsync();
        Assert.Equal((3, 1), await CountAsync(free, P));
    }

    // Row 50: a lock flipped by hand is repaired by the sweep.
    [IntegrationFact]
    public async Task Sweep_repairs_a_drifted_owner()
    {
        var me = await SeekerAsync();
        await BuyPlusAsync(me);
        var ids = await SeedAsync(me, P, 3);
        await using (var ctx = CreateContext())
        {
            var at = DateTime.UtcNow;
            await ctx.Trips.Where(t => t.Id == ids[0]).ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedAt, at));
        }
        Assert.Equal((2, 1), await CountAsync(me, P));

        await using (var ctx = CreateContext())
        {
            var (_, repaired) = await Build(ctx).Reconcile.SweepAsync(Guid.Empty, DateTime.UtcNow.AddMinutes(-10), 2000);
            Assert.True(repaired >= 1);
        }
        Assert.Equal((3, 0), await CountAsync(me, P));
    }

    [IntegrationFact]
    public async Task Sweep_finds_a_plan_change_whose_effects_never_ran()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, E, 5);
        await SetPlanAsync(row, UserPlanStatuses.Expired);

        await using (var ctx = CreateContext())
            await Build(ctx).Reconcile.SweepAsync(Guid.Empty, DateTime.UtcNow.AddMinutes(-10), 2000);
        Assert.Equal((2, 3), await CountAsync(me, E));
    }

    [IntegrationFact]
    public async Task Sweep_pages_lock_holders_by_owner_id()
    {
        var owners = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var owner = await SeekerAsync();
            await SeedAsync(owner, E, 3);
            await using var ctx = CreateContext();
            await Build(ctx).Reconcile.EnsureChangedAsync(owner);
            owners.Add(owner);
        }
        await using var c = CreateContext();
        var kit = Build(c);
        var seen = 0;
        var after = Guid.Empty;
        for (var guard = 0; guard < 10000; guard++)
        {
            var (next, _) = await kit.Reconcile.SweepAsync(after, DateTime.UtcNow.AddYears(1), 1);
            seen++;
            if (next == Guid.Empty) break;
            after = next;
        }
        Assert.True(seen >= 3);
    }

    // A lock left on a finished outing is cleared, so the sweep stops seeing its owner.
    [IntegrationFact]
    public async Task A_lock_on_a_finished_outing_is_cleared()
    {
        var me = await SeekerAsync();
        var ids = await SeedAsync(me, P, 5);
        await using (var ctx = CreateContext()) await Build(ctx).Reconcile.EnsureChangedAsync(me);
        var past = DateTime.UtcNow.AddMinutes(-5);
        await using (var ctx = CreateContext())
            await ctx.Trips.Where(t => t.Id == ids[0]).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, OutingStates.Completed).SetProperty(t => t.CompletedAt, past));

        await using (var ctx = CreateContext()) Assert.False(await Build(ctx).Reconcile.EnsureChangedAsync(me));
        await using (var ctx = CreateContext())
            Assert.Null(await ctx.Trips.AsNoTracking().Where(t => t.Id == ids[0]).Select(t => t.LockedAt).SingleAsync());
    }

    // Live hints after the commit: the owner's limits, his request list, the requesters, the open pages. Ids only.
    [IntegrationFact]
    public async Task After_commit_hints_go_to_the_owner_the_requesters_and_the_watchers()
    {
        var me = await SeekerAsync();
        var guest = await SeekerAsync();
        var ids = await SeedAsync(me, E, 3);
        await using (var ctx = CreateContext()) await OutingSeed.JoinRequestAsync(ctx, ids[0], me, guest);

        await using var c = CreateContext();
        var kit = Build(c);
        Assert.True(await kit.Reconcile.EnsureChangedAsync(me));
        Assert.Contains(kit.Hints.PlanChanged, h => h.TripId == null && h.Scope == OutingLive.Limits && h.UserIds.Contains(me));
        Assert.Contains(kit.Hints.SocialChanged, h => h.Scope == SocialLiveScopes.MyJoinRequests && h.UserIds.Contains(guest));
        Assert.Contains(kit.Hints.PlanWatchers, h => h.TripId == ids[0] && h.Scope == OutingLive.Page);
        Assert.DoesNotContain(kit.Hints.PlanWatchers, h => h.TripId == ids[2]);
    }

    [IntegrationFact]
    public async Task Apply_needs_the_callers_transaction_and_ensure_never_throws()
    {
        var me = await SeekerAsync();
        await using var ctx = CreateContext();
        var kit = Build(ctx);
        await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Reconcile.ApplyAsync(me));
        await kit.Reconcile.EnsureAsync(Guid.NewGuid());
    }

    // Statement 1: the head carries the entitlement inputs of every state in ONE read.
    [IntegrationFact]
    public async Task Head_reads_user_profile_and_entitlement_in_one_row()
    {
        var me = await SeekerAsync();
        await using (var ctx = CreateContext())
        {
            var head = await Build(ctx).Facts.HeadAsync(me);
            Assert.NotNull(head!.Profile);
            Assert.Null(head.EntitledPlanId);
            Assert.False(head.EndedRecently);
            Assert.True(Math.Abs((head.ServerNow - DateTime.UtcNow).TotalMinutes) < 5);
        }

        var sub = await PlaySubscriptionAsync(me, PlayStates.Canceled);
        var row = await BuyPlusAsync(me, playSubscriptionId: sub, playState: PlayStates.Canceled, autoRenew: false);
        await using (var ctx = CreateContext())
        {
            var head = await Build(ctx).Facts.HeadAsync(me);
            Assert.Equal(((Guid?)SeekerPlanSeed.PlusPlanId, (string?)UserPlanSources.Subscription, (string?)PlayStates.Canceled, false),
                (head!.EntitledPlanId, head.EntitledSource, head.PlayState, head.PlayAutoRenew));
            Assert.NotNull(head.PlanEndsAt);
            Assert.Null(head.HeldPlanId);
        }

        await SetSubscriptionAsync(sub, PlayStates.OnHold);
        await SetPlanAsync(row, UserPlanStatuses.Expired, playState: PlayStates.OnHold);
        await using (var ctx = CreateContext())
        {
            var head = await Build(ctx).Facts.HeadAsync(me);
            Assert.Null(head!.EntitledPlanId);
            Assert.Equal(((string?)PlayStates.OnHold, (Guid?)SeekerPlanSeed.PlusPlanId, true), (head.PlayState, head.HeldPlanId, head.EndedRecently));
        }

        await using (var ctx = CreateContext()) Assert.Null(await Build(ctx).Facts.HeadAsync(Guid.NewGuid()));
    }
}
