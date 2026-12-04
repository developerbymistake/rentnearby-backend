using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Owner;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Owner.Be3;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Limits;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.PlayBilling;

// The Seeker lock shield (04 section 4.6, rows 17-21): on hold and paused lock NOTHING; the locks come only when the hold
// ends as Expired; a recovery finds nothing to unlock. Owners keep contract D-08 (their rows hide at the hold start).
// The Play state is real rows (UserPlans + PlaySubscriptions); the sync's hook is the expiry / grant effects under the owner
// lock. Needs RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN on the build machine.
public class PlayHoldLockShieldTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private async Task<(Guid User, Guid Row, Guid Sub)> SubscriberAsync(int plans = 7, int events = 5)
    {
        var user = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(user, PlayStates.Active);
        var row = await BuyPlusAsync(user, playSubscriptionId: sub, playState: PlayStates.Active);
        await SeedAsync(user, P, plans);
        await SeedAsync(user, E, events);
        await SeedAsync(user, P, 1, JoinGenders.Women, ageMinutes: 30);
        return (user, row, sub);
    }

    // R-HOLD / R-PAUSE: the subscription's state is written, the row is Expired, the effects run.
    private async Task<int> HoldAsync((Guid User, Guid Row, Guid Sub) s, string state)
    {
        await SetSubscriptionAsync(s.Sub, state);
        await SetPlanAsync(s.Row, UserPlanStatuses.Expired, playState: state);
        return await ExpireEffectsAsync(s.User);
    }

    // Row 17, 21.
    [IntegrationTheory]
    [InlineData(PlayStates.OnHold)]
    [InlineData(PlayStates.Paused)]
    public async Task Hold_or_pause_start_locks_nothing(string state)
    {
        var s = await SubscriberAsync();
        Assert.Equal(0, await HoldAsync(s, state));

        Assert.Equal((8, 0), await CountAsync(s.User, P));
        Assert.Equal((5, 0), await CountAsync(s.User, E));
        Assert.DoesNotContain(await StateAsync(s.User), r => r.Locked);

        var limits = await LimitsAsync(s.User);
        Assert.Equal((4, 2, false, false, OwnerPlanCardStates.OnHold), (limits.Plans, limits.Events, limits.GenderOnlyTrips, limits.IsPlus, limits.PlanState));
        var counts = await CountsAsync(s.User);
        Assert.Equal((8, 0, 5, 0), (counts.OpenPlans, counts.LockedPlans, counts.OpenEvents, counts.LockedEvents));
        // The read of GET /social/me does not call it a drift either.
        Assert.False(RentNearBy.Core.Models.Outings.OutingLockRules.Drifted(counts, limits));
    }

    [IntegrationFact]
    public async Task The_shield_holds_through_the_sweep_and_the_lazy_ensure()
    {
        var s = await SubscriberAsync();
        await HoldAsync(s, PlayStates.OnHold);
        await using (var ctx = CreateContext())
        {
            var kit = Build(ctx);
            Assert.False(await kit.Reconcile.EnsureChangedAsync(s.User));
            await kit.Reconcile.SweepAsync(Guid.Empty, DateTime.UtcNow.AddMinutes(-10), 2000);
        }
        Assert.Equal((8, 0), await CountAsync(s.User, P));
    }

    // Row 19: hold -> Expired. The row was already Expired; the effects run once more on the transition and lock now.
    [IntegrationTheory]
    [InlineData(PlayStates.OnHold)]
    [InlineData(PlayStates.Paused)]
    public async Task Hold_ending_as_expired_locks_then(string state)
    {
        var s = await SubscriberAsync();
        await HoldAsync(s, state);

        await SetSubscriptionAsync(s.Sub, PlayStates.Expired);
        Assert.Equal(7, await ExpireEffectsAsync(s.User));

        // 7 plain + 1 women-only plans: the women-only locks, the newest 4 plain stay; 5 events: the newest 2 stay.
        Assert.Equal((4, 4), await CountAsync(s.User, P));
        Assert.Equal((2, 3), await CountAsync(s.User, E));
        Assert.Equal(OwnerPlanCardStates.Ended, (await LimitsAsync(s.User)).PlanState);
        Assert.Equal(0, await ExpireEffectsAsync(s.User));
    }

    // Row 20: hold -> Recovered. Nothing was locked, the paid numbers are back.
    [IntegrationFact]
    public async Task Recovery_from_hold_finds_nothing_to_unlock()
    {
        var s = await SubscriberAsync();
        await HoldAsync(s, PlayStates.OnHold);

        await SetSubscriptionAsync(s.Sub, PlayStates.Active);
        await SetPlanAsync(s.Row, UserPlanStatuses.Active, playState: PlayStates.Active);
        await GrantEffectsAsync(s.User);

        Assert.DoesNotContain(await StateAsync(s.User), r => r.Locked);
        var limits = await LimitsAsync(s.User);
        Assert.Equal((10, 6, true, OwnerPlanCardStates.Plus), (limits.Plans, limits.Events, limits.IsPlus, limits.PlanState));
    }

    // A hold that started after a real end (already locked rows) unlocks nothing: only an entitlement does.
    [IntegrationFact]
    public async Task On_hold_never_unlocks()
    {
        var user = await SeekerAsync();
        await SeedAsync(user, P, 6);
        await using (var ctx = CreateContext()) await Build(ctx).Reconcile.EnsureChangedAsync(user);
        Assert.Equal((4, 2), await CountAsync(user, P));

        await PlaySubscriptionAsync(user, PlayStates.OnHold);
        Assert.Equal(0, await ExpireEffectsAsync(user));
        Assert.Equal((4, 2), await CountAsync(user, P));
    }

    // The newest subscription decides: an old token left on hold does not shield after a newer one expired.
    [IntegrationFact]
    public async Task An_older_held_token_does_not_shield_after_a_newer_one_ended()
    {
        var s = await SubscriberAsync(plans: 6, events: 0);
        await HoldAsync(s, PlayStates.OnHold);
        await Task.Delay(20);
        await PlaySubscriptionAsync(s.User, PlayStates.Expired);
        Assert.True(await ExpireEffectsAsync(s.User) > 0);
        Assert.Equal(4, (await CountAsync(s.User, P)).Open);
    }

    // ---- V-SUB-13: the same transition through the real Play sync (PlayBillingSyncService.SyncTokenAsync), Google faked ----

    private sealed class FixedPlayClient(PlaySubscriptionSnapshot snapshot) : IPlayBillingClient
    {
        public int Gets { get; private set; }
        public bool IsConfigured => true;
        public Task<PlaySubscriptionSnapshot> GetSubscriptionAsync(string purchaseToken, CancellationToken ct = default)
        {
            Gets++;
            return Task.FromResult(snapshot);
        }
        public Task AcknowledgeAsync(string purchaseToken, string productId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RevokeAsync(string purchaseToken, PlayRefundKind kind, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string purchaseToken, PlayCancelKind kind, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<PlayVoidedPurchase>> ListVoidedSubscriptionPurchasesAsync(DateTime sinceUtc, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlayVoidedPurchase>>([]);
    }

    private sealed class CountingInvalidator : IListingCacheInvalidator
    {
        public int Busts { get; private set; }
        public Task BustForUserAsync(Guid userId, string kind) { Busts++; return Task.CompletedTask; }
        public Task BustForUsersAsync(IReadOnlyCollection<Guid> userIds, string kind) => Task.CompletedTask;
        public Task BustDistrictsAsync(string kind, IEnumerable<Guid> districtIds) => Task.CompletedTask;
    }

    private sealed class NullOwnerNotifier : IOwnerNotifier
    {
        public Task StoreAsync(IReadOnlyCollection<NoticeUpsert> notices, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAsync(string kind, Guid entityId, IReadOnlyCollection<Guid> userIds, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushAsync(IReadOnlyCollection<OwnerPush> pushes, CancellationToken ct = default) => Task.CompletedTask;
        public void Wake() { }
    }

    // The seeded Seeker catalog with the one Play price, as PlanCatalogCache reads it.
    private static PlanCatalogSnapshot PlayCatalog() => new(
    [
        SeekerPlan(false),
        SeekerPlan(true) with
        {
            Prices = [new CatalogPrice(SeekerPlanSeed.Price1mId, SeekerPlanSeed.CycleMonths, SeekerPlanSeed.Price1m, null, true, SeekerPlanSeed.PlayBasePlanId, null)],
        },
    ]);

    private sealed record SyncRun(PlaySyncResult Result, int Pushes, int Busts, int Gets, int LimitHints);

    // One notification for the token: a fresh scope (context + services), the real sync, the real slot service and lock reconcile.
    private async Task<SyncRun> SyncAsync(string token, PlaySubscriptionSnapshot snapshot)
    {
        await using var ctx = CreateContext();
        var catalog = PlayCatalog();
        var kit = Build(ctx, catalog: catalog);
        var plans = new FixedPlanCatalog(catalog);
        var payment = new FixedPaymentFeature(PaymentFeatureStates.On());
        var planRows = new PlanLimitsReconcile(ctx, plans, payment, null!, new NullOwnerNotifier(), NullLogger<PlanLimitsReconcile>.Instance);
        var slots = new PlanSlotService(ctx, null!, plans, payment, planRows, kit.Reconcile);
        var client = new FixedPlayClient(snapshot);
        var publisher = new RecordingPublisher();
        var invalidator = new CountingInvalidator();
        var sync = new PlayBillingSyncService(ctx, new UnitOfWork(ctx), new PlaySubscriptionRepository(ctx), client, null!, null!, plans, slots,
            invalidator, publisher, Options.Create(new PlayBillingOptions { PackageName = "app.test", AccountIdSalt = new string('s', 40) }),
            NullLogger<PlayBillingSyncService>.Instance);

        var before = await PushRowsAsync();
        var result = await sync.SyncTokenAsync(new PlaySyncRequest(token, PurchaseSources.Rtdn));
        return new SyncRun(result, await PushRowsAsync() - before, invalidator.Busts, client.Gets, kit.Hints.PlanChanged.Count);
    }

    // The end notice is an outbox push row, not a broker publish.
    private async Task<int> PushRowsAsync()
    {
        await using var ctx = CreateContext();
        return await ctx.OutboxMessages.CountAsync(m => m.Key.StartsWith("ev:"));
    }

    private static PlaySubscriptionSnapshot ExpiredSnapshot(string token) => new PlaySnapshotBuilder()
        .WithToken(token)
        .WithState(PlayStates.Expired)
        .WithLineItems(new PlayLineItemBuilder()
            .WithProduct(SeekerPlanSeed.PlayProductId)
            .WithBasePlan(SeekerPlanSeed.PlayBasePlanId)
            .WithExpiry(DateTime.UtcNow.AddHours(-1))
            .WithAutoRenew(false)
            .WithOrder("GPA.hold-ended-1")
            .Build())
        .Build();

    // Row 19 through SyncTokenAsync: stored state ON_HOLD / PAUSED (row already Expired, nothing locked), Google says EXPIRED.
    // 10 open plans become the 4 newest open + 6 locked; the same notification again changes nothing and pushes nothing.
    [IntegrationTheory]
    [InlineData(PlayStates.OnHold)]
    [InlineData(PlayStates.Paused)]
    public async Task The_play_sync_of_a_hold_that_ended_as_expired_locks_once(string held)
    {
        var user = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(user, PlayStates.Active);
        var row = await BuyPlusAsync(user, playSubscriptionId: sub, playState: PlayStates.Active);
        var plans = await SeedAsync(user, P, 10);
        Assert.Equal(0, await HoldAsync((user, row, sub), held));
        Assert.Equal((10, 0), await CountAsync(user, P));

        var token = $"token-{sub:N}";
        var first = await SyncAsync(token, ExpiredSnapshot(token));

        Assert.Equal(PlaySyncOutcome.Expired, first.Result.Outcome);
        Assert.Equal((4, 6), await CountAsync(user, P));
        var state = await StateAsync(user);
        Assert.Equal(plans.Take(6), state.Where(r => r.Locked).Select(r => r.Id));
        Assert.Equal(plans.Skip(6), state.Where(r => !r.Locked).Select(r => r.Id));
        Assert.Equal((1, 1, 1), (first.Gets, first.Pushes, first.Busts));
        Assert.True(first.LimitHints > 0, "the limits hint of the owner goes after the commit");

        await using (var ctx = CreateContext())
        {
            var stored = await ctx.PlaySubscriptions.AsNoTracking().SingleAsync(s => s.Id == sub);
            Assert.Equal((PlayStates.Expired, PlayMappingStatuses.Mapped, (Guid?)user), (stored.State, stored.MappingStatus, stored.UserId));
            Assert.Equal(UserPlanStatuses.Expired, (await ctx.UserPlans.AsNoTracking().SingleAsync(u => u.Id == row)).Status);
            Assert.Equal(1, await ctx.NotificationEvents.AsNoTracking().CountAsync(n => n.TargetUserId == user));
            Assert.Equal(6, (await ctx.Set<RentNearBy.Core.Entities.Buddy.UserNotice>().AsNoTracking()
                .SingleAsync(n => n.UserId == user && n.Kind == NoticeKinds.PlanLimitsChanged)).Amount);
        }
        var limits = await LimitsAsync(user);
        Assert.Equal((4, OwnerPlanCardStates.Ended), (limits.Plans, limits.PlanState));

        var second = await SyncAsync(token, ExpiredSnapshot(token));

        Assert.Equal(PlaySyncOutcome.Expired, second.Result.Outcome);
        Assert.Equal((0, 0, 0), (second.Pushes, second.Busts, second.LimitHints));
        Assert.Equal(state, await StateAsync(user));
        await using (var ctx = CreateContext())
            Assert.Equal(1, await ctx.NotificationEvents.AsNoTracking().CountAsync(n => n.TargetUserId == user));
    }

    // The sync writes the subscription's new state BEFORE the effects read it, and runs the effects on hold -> Expired.
    [Fact]
    public void The_play_sync_flushes_the_state_before_the_effects_and_runs_them_when_a_hold_ends()
    {
        var sync = OutingModel.Sources("RentNearBy.Infrastructure", "Services").Single(f => f.Path.EndsWith("PlayBillingSyncService.cs", StringComparison.Ordinal)).Text;
        var normalised = System.Text.RegularExpressions.Regex.Replace(sync, @"\s+", " ");
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(normalised, @"await db\.SaveChangesAsync\(\); await slots\.ExpireEffectsAsync\(").Count);
        var holdEnd = normalised.IndexOf("prevState is PlayStates.OnHold or PlayStates.Paused)", StringComparison.Ordinal);
        Assert.True(holdEnd > 0);
        var effects = normalised.IndexOf("await slots.ExpireEffectsAsync(userId, ownedPlan.FeatureKey);", holdEnd, StringComparison.Ordinal);
        var notice = normalised.IndexOf("PlanNotifications.Ended(userId, ownedPlan.FeatureKey", holdEnd, StringComparison.Ordinal);
        Assert.True(effects > holdEnd && effects < notice, "the effects of a hold that ended run before its end notice");
    }

    // Owners keep D-08: the shield is the Seeker limits read, the listing path never asks it.
    [Fact]
    public void The_shield_is_seeker_only()
    {
        var slot = OutingModel.Sources("RentNearBy.Infrastructure", "Services").Single(f => f.Path.EndsWith("PlanSlotService.cs", StringComparison.Ordinal)).Text;
        Assert.Contains("if (featureKey == PlanFeatures.Seeker)", slot);
        Assert.Contains("await planRows.ApplyForOwnerAsync(userId, featureKey, limits);", slot);
        var limits = OutingModel.Sources("RentNearBy.Infrastructure", "Services", "Social").Single(f => f.Path.EndsWith("SeekerLimitsService.cs", StringComparison.Ordinal)).Text;
        Assert.Contains("forLock && e.HeldPlanId", limits);
        var facts = OutingModel.Sources("RentNearBy.Infrastructure", "Services", "Outings").Single(f => f.Path.EndsWith("OutingLimitFacts.cs", StringComparison.Ordinal)).Text;
        Assert.Contains("PlanFeatures.Seeker && s.MappingStatus == PlayMappingStatuses.Mapped", facts);
    }

    [Fact]
    public void Hold_notice_of_a_seeker_says_nothing_is_locked()
    {
        var user = Guid.NewGuid();
        var seeker = RentNearBy.Infrastructure.Services.PlanNotifications.ForSeekerHold(
            RentNearBy.Infrastructure.Services.PlanNotifications.OnHold(user, PlanFeatures.Seeker, SeekerPlanSeed.PlusName), PlanFeatures.Seeker);
        Assert.EndsWith("Nothing is locked yet.", seeker.Body);
        var owner = RentNearBy.Infrastructure.Services.PlanNotifications.ForSeekerHold(
            RentNearBy.Infrastructure.Services.PlanNotifications.OnHold(user, ListingKinds.Stay, "Stay Plus"), ListingKinds.Stay);
        Assert.DoesNotContain("locked", owner.Body);
        Assert.Equal(UserNotificationRoutes.Plans, seeker.ActionRoute);
    }
}
