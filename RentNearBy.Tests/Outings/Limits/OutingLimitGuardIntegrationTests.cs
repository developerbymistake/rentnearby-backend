using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Limits;

// Create enforcement on a real database, for a plan AND an event (04 section 11 rows 1-12, 15-18, 21-24 rewritten, 35, 39,
// 52). Free 4 / 2, Plus 10 / 6. Needs RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN on the build machine.
public class OutingLimitGuardIntegrationTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private static int FreeOf(string kind) => kind == E ? 2 : 4;

    private static int PaidOf(string kind) => kind == E ? 6 : 10;

    private static string LimitType(string kind) => kind == E ? SocialErrorTypes.EventLimitReached : SocialErrorTypes.PlanLimitReached;

    // Rows 1, 2.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Free_creates_up_to_the_limit_and_is_refused_at_it(string kind)
    {
        var me = await SeekerAsync();
        for (var i = 0; i < FreeOf(kind); i++) Assert.Null(await CreateAsync(me, kind));

        var refusal = await CreateAsync(me, kind);
        Assert.Equal(LimitType(kind), refusal!.ErrorType);
        var data = Assert.IsType<LimitData>(refusal.Data);
        Assert.Equal((OutingKinds.ToWire(kind), FreeOf(kind), FreeOf(kind), 0), (data.Kind, data.Limit, data.Used, data.Locked));
        Assert.Equal((FreeOf(kind), PaidOf(kind), true, OwnerPlanCardStates.Free), (data.FreeLimit, data.PaidLimit, data.CanUpgrade, data.PlanState));
        Assert.Equal((FreeOf(kind), 0), await CountAsync(me, kind));
    }

    // The two kinds have their own limit.
    [IntegrationFact]
    public async Task A_full_plan_limit_does_not_block_an_event_and_the_other_way()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, P, 4);
        Assert.Null(await CreateAsync(me, E));
        Assert.Null(await CreateAsync(me, E));
        Assert.NotNull(await CreateAsync(me, E));
        Assert.NotNull(await CreateAsync(me, P));
    }

    // Row 3: the Plus prompt is for the woman only; the creator-gender rule runs before this guard (BE-1).
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Free_women_only_is_refused_with_plus_required(string kind)
    {
        var me = await SeekerAsync();
        var refusal = await CreateAsync(me, kind, JoinGenders.Women);
        Assert.Equal(SocialErrorTypes.PlusRequired, refusal!.ErrorType);
        var json = System.Text.Json.JsonSerializer.Serialize(refusal.Data);
        Assert.Equal("""{"feature":"womenOnly","canUpgrade":true,"planState":"Free"}""", json);
        Assert.Equal((0, 0), await CountAsync(me, kind));
    }

    [IntegrationFact]
    public async Task Men_only_needs_no_plus_key()
    {
        var me = await SeekerAsync(SocialGenders.Male);
        Assert.Null(await CreateAsync(me, P, JoinGenders.Men));
    }

    // Row 5.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Deleting_one_at_the_limit_frees_a_slot(string kind)
    {
        var me = await SeekerAsync();
        var ids = await SeedAsync(me, kind, FreeOf(kind));
        Assert.NotNull(await CreateAsync(me, kind));
        await DeleteAsync(ids[0]);
        Assert.Null(await CreateAsync(me, kind));
    }

    // Row 6: a finished outing (completed, or past its end instant) does not count.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Finished_outings_do_not_count(string kind)
    {
        var me = await SeekerAsync();
        var done = await SeedAsync(me, kind, 4);
        await using (var ctx = CreateContext())
        {
            var past = DateTime.UtcNow.AddMinutes(-5);
            await ctx.Trips.Where(t => t.Id == done[0] || t.Id == done[1]).ExecuteUpdateAsync(s => s.SetProperty(t => t.EndsAt, past));
            await ctx.Trips.Where(t => t.Id == done[2] || t.Id == done[3]).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, OutingStates.Completed).SetProperty(t => t.CompletedAt, past));
        }
        for (var i = 0; i < FreeOf(kind); i++) Assert.Null(await CreateAsync(me, kind));
        Assert.NotNull(await CreateAsync(me, kind));
    }

    // Joined outings never count (the old rule counted them).
    [IntegrationFact]
    public async Task Joined_outings_never_use_a_slot()
    {
        var me = await SeekerAsync();
        var host = await SeekerAsync();
        var theirs = await SeedAsync(host, P, 4);
        await using (var ctx = CreateContext())
            foreach (var trip in theirs) await BuddySeed.MembersAsync(ctx, trip, host, [me]);
        for (var i = 0; i < 4; i++) Assert.Null(await CreateAsync(me, P));
        Assert.NotNull(await CreateAsync(me, P));
    }

    // Rows 8, 9, 10, 11, 12, 15, 16: every entitled state.
    [IntegrationTheory]
    [InlineData(P, UserPlanSources.Subscription, PlayStates.Active, true, OwnerPlanCardStates.Plus)]
    [InlineData(E, UserPlanSources.Subscription, PlayStates.Active, true, OwnerPlanCardStates.Plus)]
    [InlineData(P, UserPlanSources.Trial, null, true, OwnerPlanCardStates.Trial)]
    [InlineData(E, UserPlanSources.Subscription, PlayStates.Canceled, false, OwnerPlanCardStates.Cancelled)]
    [InlineData(P, UserPlanSources.Subscription, PlayStates.InGracePeriod, true, OwnerPlanCardStates.Grace)]
    [InlineData(E, UserPlanSources.AdminGrant, null, true, OwnerPlanCardStates.AdminGrant)]
    public async Task Entitled_states_create_up_to_the_paid_limit_with_women_only(string kind, string source, string? playState, bool autoRenew, string state)
    {
        var me = await SeekerAsync();
        Guid? sub = playState is null ? null : await PlaySubscriptionAsync(me, playState);
        await BuyPlusAsync(me, source, playSubscriptionId: sub, playState: playState, autoRenew: autoRenew);

        Assert.Null(await CreateAsync(me, kind, JoinGenders.Women));
        for (var i = 1; i < PaidOf(kind); i++) Assert.Null(await CreateAsync(me, kind));

        var refusal = await CreateAsync(me, kind);
        Assert.Equal(LimitType(kind), refusal!.ErrorType);
        var data = Assert.IsType<LimitData>(refusal.Data);
        Assert.Equal((PaidOf(kind), PaidOf(kind), false, state), (data.Limit, data.Used, data.CanUpgrade, data.PlanState));
        Assert.NotNull(data.EndsAt);
    }

    // Rows 17, 18, 21: on hold and paused create on the Free numbers and may not make a women-only outing.
    [IntegrationTheory]
    [InlineData(P, PlayStates.OnHold)]
    [InlineData(E, PlayStates.OnHold)]
    [InlineData(P, PlayStates.Paused)]
    [InlineData(E, PlayStates.Paused)]
    public async Task On_hold_and_paused_create_on_the_free_numbers(string kind, string playState)
    {
        var me = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(me, PlayStates.Active);
        var row = await BuyPlusAsync(me, playSubscriptionId: sub, playState: PlayStates.Active);
        await SeedAsync(me, kind, FreeOf(kind) + 3);
        await SetSubscriptionAsync(sub, playState);
        await SetPlanAsync(row, UserPlanStatuses.Expired, playState: playState);
        await ExpireEffectsAsync(me);

        var refusal = await CreateAsync(me, kind);
        var data = Assert.IsType<LimitData>(refusal!.Data);
        Assert.Equal((FreeOf(kind), FreeOf(kind) + 3, 0, OwnerPlanCardStates.OnHold), (data.Limit, data.Used, data.Locked, data.PlanState));
        Assert.Equal(SocialErrorTypes.PlusRequired, (await CreateAsync(me, kind, JoinGenders.Women))!.ErrorType);
    }

    // Rows 22-24 rewritten (C9): locked rows do not count; deleting an OPEN one frees a slot and unlocks nothing.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task After_expiry_locked_rows_are_told_but_not_counted_and_stay_locked(string kind)
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, kind, FreeOf(kind) + 3);
        await SetPlanAsync(row, UserPlanStatuses.Expired);
        await ExpireEffectsAsync(me);
        Assert.Equal((FreeOf(kind), 3), await CountAsync(me, kind));

        var full = Assert.IsType<LimitData>((await CreateAsync(me, kind))!.Data);
        Assert.Equal((FreeOf(kind), 3, OwnerPlanCardStates.Ended), (full.Used, full.Locked, full.PlanState));

        var open = (await StateAsync(me)).First(r => r.Kind == kind && !r.Locked);
        await DeleteAsync(open.Id);
        Assert.Equal((FreeOf(kind) - 1, 3), await CountAsync(me, kind));
        Assert.Null(await CreateAsync(me, kind));
        Assert.Equal((FreeOf(kind), 3), await CountAsync(me, kind));
    }

    // Row 35: a pending purchase grants nothing.
    [IntegrationFact]
    public async Task Pending_purchase_creates_on_the_free_numbers()
    {
        var me = await SeekerAsync();
        await PlaySubscriptionAsync(me, PlayStates.Pending);
        await SeedAsync(me, P, 4);
        var data = Assert.IsType<LimitData>((await CreateAsync(me, P))!.Data);
        Assert.Equal((4, OwnerPlanCardStates.Free), (data.Limit, data.PlanState));
    }

    // Row 39.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Payment_off_gives_the_highest_numbers_to_everyone(string kind)
    {
        var me = await SeekerAsync();
        Assert.Null(await CreateAsync(me, kind, JoinGenders.Women, paymentOn: false));
        for (var i = 1; i < PaidOf(kind); i++) Assert.Null(await CreateAsync(me, kind, paymentOn: false));
        var data = Assert.IsType<LimitData>((await CreateAsync(me, kind, paymentOn: false))!.Data);
        Assert.Equal((PaidOf(kind), false, OwnerPlanCardStates.PaymentOff), (data.Limit, data.CanUpgrade, data.PlanState));
    }

    // Row 52: the entitlement is read from the database inside the create, so a purchase counts at once.
    [IntegrationFact]
    public async Task A_purchase_counts_on_the_very_next_create()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, E, 2);
        Assert.NotNull(await CreateAsync(me, E));
        await BuyPlusAsync(me);
        Assert.Null(await CreateAsync(me, E));
    }

    // The limits are read AFTER the lock, even when the request already read them (the memo is replaced).
    [IntegrationFact]
    public async Task The_guard_reads_fresh_limits_after_the_lock()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, P, 4);
        await using var ctx = CreateContext();
        var kit = Build(ctx);
        Assert.True((await kit.Limits.GetAsync(me)).IsPlus);
        await SetPlanAsync(row, UserPlanStatuses.Expired);

        await using var tx = await ctx.Database.BeginTransactionAsync();
        var refusal = await kit.Guard.RefusalUnderLockAsync(me, P, JoinGenders.Anyone);
        await tx.RollbackAsync();
        Assert.Equal(SocialErrorTypes.PlanLimitReached, refusal!.ErrorType);
        Assert.False((await kit.Limits.GetAsync(me)).IsPlus);
    }

    [IntegrationFact]
    public async Task The_guard_needs_the_callers_transaction()
    {
        var me = await SeekerAsync();
        await using var ctx = CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Build(ctx).Guard.RefusalUnderLockAsync(me, P, JoinGenders.Anyone));
    }

    // Admin-editable numbers: the guard follows the catalog, never a constant.
    [IntegrationFact]
    public async Task The_limit_is_the_catalog_value()
    {
        var me = await SeekerAsync();
        var catalog = Catalog(free: new() { [SeekerPlanKeys.Plans] = 1, [SeekerPlanKeys.Events] = 0 });
        Assert.Null(await CreateAsync(me, P, catalog: catalog));
        Assert.Equal(1, Assert.IsType<LimitData>((await CreateAsync(me, P, catalog: catalog))!.Data).Limit);
        Assert.Equal(SocialErrorTypes.EventLimitReached, (await CreateAsync(me, E, catalog: catalog))!.ErrorType);
    }

    // Statement 2 of GET /social/me.
    [IntegrationFact]
    public async Task Counts_split_open_and_locked_by_kind_and_see_my_waiting_requests()
    {
        var me = await SeekerAsync();
        var host = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, P, 5);
        await SeedAsync(me, E, 3);
        await SeedAsync(me, P, 1, JoinGenders.Women, ageMinutes: 60);
        var theirs = await SeedAsync(host, P, 2);
        await using (var ctx = CreateContext())
        {
            await OutingSeed.JoinRequestAsync(ctx, theirs[0], host, me);
            await OutingSeed.JoinRequestAsync(ctx, theirs[1], host, me);
        }
        Assert.Equal(new OwnerCounts(6, 0, 3, 0, true, 2), await CountsAsync(me));

        await SetPlanAsync(row, UserPlanStatuses.Expired);
        await ExpireEffectsAsync(me);
        Assert.Equal(new OwnerCounts(4, 2, 2, 1, false, 2), await CountsAsync(me));
    }
}
