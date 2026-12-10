using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Limits;

// Pure rules of the lock and the create limit: allow-list, refusal data, drift pre-filter, copy, lock key and source guards.
public class OutingLockRulesTests
{
    private const string P = OutingKinds.Plan;
    private const string E = OutingKinds.Event;

    [Theory]
    [InlineData("GET", "/api/v1/trips/{id:guid}", true)]
    [InlineData("HEAD", "/api/v1/trips/{id:guid}/members", true)]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}", true)]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}/", true)]
    [InlineData("POST", "/api/v1/trips/{id:guid}/leave", true)]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}/members/{userId:guid}", true)]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}/invites/{userId:guid}", true)]
    [InlineData("POST", "/api/v1/trips/{tripId:guid}/payments/said-paid", true)]
    [InlineData("POST", "/api/v1/trips/{tripId:guid}/payments/{paymentId:guid}/received", true)]
    [InlineData("PUT", "/api/v1/trips/{id:guid}", false)]
    [InlineData("PUT", "/api/v1/trips/{id:guid}/places", false)]
    [InlineData("PUT", "/api/v1/trips/{id:guid}/travel", false)]
    [InlineData("POST", "/api/v1/trips/{id:guid}/invites", false)]
    [InlineData("POST", "/api/v1/trips/{id:guid}/invite-link/rotate", false)]
    [InlineData("POST", "/api/v1/trips/{id:guid}/join-requests", false)]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}/banned/{userId:guid}", false)]
    [InlineData("POST", "/api/v1/trips/{tripId:guid}/taxi-request", false)]
    [InlineData("POST", "/api/v1/trips/{tripId:guid}/enquiries", false)]
    [InlineData("PUT", "/api/v1/trips/{tripId:guid}/expenses/{expenseId:guid}", false)]
    [InlineData("DELETE", "/api/v1/trips/{tripId:guid}/expenses/{expenseId:guid}", false)]
    [InlineData("POST", "/api/v1/trips/{tripId:guid}/complete", false)]
    public void Write_allow_list(string method, string pattern, bool allowed)
        => Assert.Equal(allowed, OutingLockRules.WriteAllowed(method, pattern));

    [Theory]
    [InlineData("/api/v1/trips/{tripId:guid}/expenses/{expenseId:guid}", true)]
    [InlineData("/api/v1/trips/{tripId:guid}/expenses/share-with", true)]
    [InlineData("/api/v1/trips/{tripId:guid}/expense-requests/{requestId:guid}/accept", true)]
    [InlineData("/api/v1/trips/{tripId:guid}/complete", true)]
    [InlineData("/api/v1/trips/{tripId:guid}/mute", true)]
    [InlineData("/api/v1/trips/{tripId:guid}/problems", true)]
    [InlineData("/api/v1/trips/{id:guid}", false)]
    [InlineData("/api/v1/trips/{id:guid}/places", false)]
    [InlineData("/api/v1/trips/{id:guid}/invites", false)]
    [InlineData("/api/v1/trips/{id:guid}/join-requests", false)]
    [InlineData("/api/v1/trips/{tripId:guid}/taxi-request", false)]
    public void A_completed_outing_keeps_only_its_after_trip_writes(string pattern, bool allowed)
        => Assert.Equal(allowed, OutingLockRules.FinishedWriteAllowed(pattern));

    [Fact]
    public void The_owner_lock_key_is_the_old_slot_key_so_old_callers_serialise_with_it()
    {
        var user = Guid.Parse("11111111-1111-4111-8111-111111111111");
        Assert.Equal(BuddyPairs.TripSlotsLockKey(user), OutingLockRules.OwnerLockKey(user));
        Assert.Contains("pg_advisory_xact_lock(hashtextextended(@key, 0))", OutingOwnerLock.Sql);
    }

    [Theory]
    [InlineData(OwnerPlanCardStates.Free, false, OutingLockReasons.Plan)]
    [InlineData(OwnerPlanCardStates.Ended, false, OutingLockReasons.Plan)]
    [InlineData(OwnerPlanCardStates.OnHold, false, OutingLockReasons.Plan)]
    [InlineData(OwnerPlanCardStates.Plus, true, OutingLockReasons.OverLimit)]
    [InlineData(OwnerPlanCardStates.Trial, true, OutingLockReasons.OverLimit)]
    [InlineData(OwnerPlanCardStates.Cancelled, true, OutingLockReasons.OverLimit)]
    [InlineData(OwnerPlanCardStates.Grace, true, OutingLockReasons.OverLimit)]
    [InlineData(OwnerPlanCardStates.AdminGrant, true, OutingLockReasons.OverLimit)]
    [InlineData(OwnerPlanCardStates.PaymentOff, true, OutingLockReasons.OverLimit)]
    public void Entitled_states_and_the_lock_reason(string state, bool entitled, string reason)
    {
        Assert.Equal(entitled, OutingLockRules.Entitled(state));
        Assert.Equal(reason, OutingLockRules.ReasonOf(state));
        Assert.Equal(state == OwnerPlanCardStates.OnHold, OutingLockRules.Shielded(state));
    }

    // ------------------------------------------------------------------------------------------------ create refusal

    [Theory]
    [InlineData(P, 3, false)]
    [InlineData(P, 4, true)]
    [InlineData(P, 5, true)]
    [InlineData(E, 1, false)]
    [InlineData(E, 2, true)]
    public void Free_refuses_at_the_limit_only(string kind, int open, bool refused)
    {
        var counts = kind == P ? new OwnerCounts(open, 0, 0, 0, false, 0) : new OwnerCounts(0, 0, open, 0, false, 0);
        var refusal = OutingLimitGuard.Refusal(kind, SocialTestSeams.SeekerLimitsOf(4), counts);
        Assert.Equal(refused, refusal is not null);
        if (refusal is null) return;
        Assert.Equal(kind == P ? SocialErrorTypes.PlanLimitReached : SocialErrorTypes.EventLimitReached, refusal.ErrorType);
        var data = Assert.IsType<LimitData>(refusal.Data);
        Assert.Equal(OutingKinds.ToWire(kind), data.Kind);
        Assert.Equal((kind == P ? 4 : 2, open, 0), (data.Limit, data.Used, data.Locked));
        Assert.Equal((kind == P ? 4 : 2, kind == P ? 10 : 6), (data.FreeLimit, data.PaidLimit));
        Assert.True(data.CanUpgrade);
        Assert.Equal(OwnerPlanCardStates.Free, data.PlanState);
        Assert.Null(data.EndsAt);
    }

    // Rows 22-24 rewritten: locked rows are told, never counted.
    [Fact]
    public void Locked_rows_do_not_count_toward_the_limit()
    {
        var limits = SocialTestSeams.SeekerLimitsOf(4);
        Assert.Null(OutingLimitGuard.Refusal(P, limits, new OwnerCounts(3, 3, 0, 0, false, 0)));
        var full = OutingLimitGuard.Refusal(P, limits, new OwnerCounts(4, 3, 0, 0, false, 0));
        Assert.Equal(3, Assert.IsType<LimitData>(full!.Data).Locked);
    }

    [Fact]
    public void Plus_at_its_limit_is_refused_without_an_upgrade_offer()
    {
        var limits = SocialTestSeams.SeekerLimitsOf(10, plus: true);
        Assert.Null(OutingLimitGuard.Refusal(P, limits, new OwnerCounts(9, 0, 6, 0, false, 0)));
        var plans = Assert.IsType<LimitData>(OutingLimitGuard.Refusal(P, limits, new OwnerCounts(10, 0, 0, 0, false, 0))!.Data);
        Assert.False(plans.CanUpgrade);
        Assert.Equal(OwnerPlanCardStates.Plus, plans.PlanState);
        Assert.NotNull(plans.EndsAt);
        Assert.NotNull(OutingLimitGuard.Refusal(E, limits, new OwnerCounts(0, 0, 6, 0, false, 0)));
    }

    [Fact]
    public void Limit_data_serialises_like_the_contract_sample()
    {
        var refusal = OutingLimitGuard.Refusal(P, SocialTestSeams.SeekerLimitsOf(4), new OwnerCounts(4, 0, 0, 0, false, 0))!;
        var json = System.Text.Json.JsonSerializer.Serialize(refusal.Data, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal("""{"kind":"plan","limit":4,"used":4,"locked":0,"freeLimit":4,"paidLimit":10,"canUpgrade":true,"planState":"Free"}""", json);
    }

    [Fact]
    public void Locked_data_of_the_owner_names_the_kind_state_and_reason()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(OutingLockRules.LockedData(E, SocialTestSeams.SeekerLimitsOf(4)));
        Assert.Equal("""{"kind":"event","canUpgrade":true,"planState":"Free","lockReason":"plan"}""", json);
        var plus = System.Text.Json.JsonSerializer.Serialize(OutingLockRules.LockedData(P, SocialTestSeams.SeekerLimitsOf(10, plus: true)));
        Assert.Contains("\"lockReason\":\"overLimit\"", plus);
    }

    // ------------------------------------------------------------------------------------------------ drift pre-filter

    [Fact]
    public void No_drift_for_a_free_owner_inside_his_limits()
        => Assert.False(OutingLockRules.Drifted(new OwnerCounts(4, 3, 2, 1, false, 0), SocialTestSeams.SeekerLimitsOf(4)));

    [Theory]
    [InlineData(5, 0, 0, 0, false)]
    [InlineData(0, 0, 3, 0, false)]
    [InlineData(1, 0, 0, 0, true)]
    public void A_free_owner_drifts_above_the_limit_or_with_open_women_only(int openPlans, int lockedPlans, int openEvents, int lockedEvents, bool women)
        => Assert.True(OutingLockRules.Drifted(new OwnerCounts(openPlans, lockedPlans, openEvents, lockedEvents, women, 0), SocialTestSeams.SeekerLimitsOf(4)));

    [Fact]
    public void An_entitled_owner_drifts_only_with_locked_rows_under_the_bound_or_above_the_paid_limit()
    {
        var plus = SocialTestSeams.SeekerLimitsOf(10, plus: true);
        Assert.False(OutingLockRules.Drifted(new OwnerCounts(10, 4, 6, 2, true, 0), plus));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(9, 1, 0, 0, false, 0), plus));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(0, 0, 5, 1, false, 0), plus));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(11, 0, 0, 0, false, 0), plus));
    }

    // Shield: on hold the creation numbers are Free, but 7 open plans are not a drift and nothing unlocks.
    [Fact]
    public void On_hold_is_never_a_drift_inside_the_paid_numbers()
    {
        var held = SocialTestSeams.SeekerLimitsOf(4) with { PlanState = OwnerPlanCardStates.OnHold };
        Assert.False(OutingLockRules.Drifted(new OwnerCounts(7, 0, 5, 0, true, 0), held));
        Assert.False(OutingLockRules.Drifted(new OwnerCounts(3, 2, 0, 0, false, 0), held));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(11, 0, 0, 0, false, 0), held));
    }

    // ------------------------------------------------------------------------------------------------ copy

    [Theory]
    [InlineData(0, 0, "Bakhli Plus has ended. You are on the free plan now.")]
    [InlineData(1, 0, "Plus ended. 1 plan is locked. Subscribe again to unlock it, or delete some.")]
    [InlineData(3, 0, "Plus ended. 3 plans are locked. Subscribe again to unlock them, or delete some.")]
    [InlineData(0, 1, "Plus ended. 1 event is locked. Subscribe again to unlock it, or delete some.")]
    [InlineData(0, 2, "Plus ended. 2 events are locked. Subscribe again to unlock them, or delete some.")]
    [InlineData(3, 1, "Plus ended. 3 plans and 1 event are locked. Subscribe again to unlock them, or delete some.")]
    [InlineData(1, 4, "Plus ended. 1 plan and 4 events are locked. Subscribe again to unlock them, or delete some.")]
    public void End_notice_copy(int plans, int events, string expected) => Assert.Equal(expected, SeekerPlanCopy.Ended(plans, events));

    [Fact]
    public void Hold_and_reminder_copy()
    {
        Assert.Equal(" Nothing is locked yet.", SeekerPlanCopy.HoldNothingLocked);
        Assert.Equal(string.Empty, SeekerPlanCopy.WillLock(0));
        Assert.Equal(" 3 will be locked.", SeekerPlanCopy.WillLock(3));
        Assert.Equal("Plus ended", SeekerPlanCopy.EndedTitle);
    }

    // The non-owner body never says why the outing is read-only.
    [Fact]
    public void Read_only_message_has_no_billing_word()
    {
        var message = SocialErrorTypes.ReadOnlyMessage.ToLowerInvariant();
        foreach (var word in new[] { "lock", "subscri", "plus", "pay", "billing" }) Assert.DoesNotContain(word, message);
        Assert.Equal(SocialErrorTypes.OutingReadOnly, OutingWriteGate.Refusal(OutingStates.Active, DateTime.UtcNow, null, isOwner: false));
        Assert.Equal(SocialErrorTypes.ItemLockedByPlan, OutingWriteGate.Refusal(OutingStates.Active, DateTime.UtcNow, null, isOwner: true));
    }

    // ------------------------------------------------------------------------------------------------ source guards

    private static string Src(params string[] parts) => string.Join('\n', OutingModel.Sources(parts).Select(f => f.Text));

    // RR-3 / RR-2: the static slot counter and its route are gone from the code (the lock helper keeps its name).
    [Fact]
    public void No_slot_counter_class_and_no_slots_route_in_the_backend()
    {
        foreach (var project in new[] { "RentNearBy.Api", "RentNearBy.Infrastructure", "RentNearBy.Core" })
        {
            var text = Src(project);
            Assert.DoesNotContain("TripSlots.", text.Replace("BuddyLocks.LockTripSlotsAsync", string.Empty).Replace("BuddyPairs.TripSlotsLockKey", string.Empty));
            Assert.DoesNotContain("class TripSlots", text);
            Assert.DoesNotContain("TripSlotHandlers", text);
            Assert.DoesNotContain("TripSlotsDto", text);
            Assert.DoesNotContain("\"/slots\"", text);
        }
    }

    [Fact]
    public void The_reconcile_is_the_only_writer_of_the_lock_column()
    {
        foreach (var (path, text) in OutingModel.Sources("RentNearBy.Infrastructure").Concat(OutingModel.Sources("RentNearBy.Api")))
        {
            if (path.EndsWith("OutingLockReconcile.cs", StringComparison.Ordinal) || path.Contains("Migrations", StringComparison.Ordinal)) continue;
            Assert.False(text.Contains("SET \"LockedAt\"", StringComparison.Ordinal), $"{path}: writes LockedAt");
            Assert.False(text.Contains("SetProperty(t => t.LockedAt", StringComparison.Ordinal), $"{path}: writes LockedAt");
        }
    }

    // R-M15: the plan pipeline's owner lock and the reconcile's own never block child inserts.
    [Fact]
    public void Owner_row_locks_are_no_key_update()
    {
        var planSlot = OutingModel.Sources("RentNearBy.Infrastructure", "Services").Single(f => f.Path.EndsWith("PlanSlotService.cs", StringComparison.Ordinal)).Text;
        Assert.Contains("FOR NO KEY UPDATE", planSlot);
        Assert.DoesNotContain("FOR UPDATE", planSlot.Replace("FOR NO KEY UPDATE", string.Empty));
        Assert.Contains(OutingSql.RowLock, OutingLockReconcile.LockOwnerSql);
    }

    // R-M22: the sweep reads lock holders and changed plan rows, never the whole Trips table.
    [Fact]
    public void Sweep_statements_are_bound_to_their_indexes()
    {
        Assert.Contains("\"LockedAt\" IS NOT NULL", OutingLockReconcile.LockedOwnersSql);
        Assert.Contains("\"OwnerUserId\" > @after", OutingLockReconcile.LockedOwnersSql);
        Assert.Contains("LIMIT @take", OutingLockReconcile.LockedOwnersSql);
        Assert.Contains("up.\"UpdatedAt\" >= @since", OutingLockReconcile.ChangedPlanOwnersSql);
        Assert.DoesNotContain("\"Trips\"", OutingLockReconcile.ChangedPlanOwnersSql);
        Assert.Equal(2000, OutingLockRules.SweepOwnersPerTick);
        Assert.Equal(200, OutingLockRules.ReconcileBatch);
    }

    [Fact]
    public void Statements_use_the_one_active_and_open_definition()
    {
        Assert.Contains(OutingSql.Active("t"), OutingLimitFacts.CountsSql);
        Assert.Contains(OutingSql.Active("t"), OutingLockReconcile.RowsSql);
        Assert.Contains("CASE WHEN \"Id\" = ANY(@lock) THEN now() ELSE NULL END", OutingLockReconcile.ApplySql);
        Assert.Contains($"'{JoinRequestStatuses.Closed}'", OutingLockReconcile.CloseRequestsSql);
        Assert.DoesNotContain("TripMembers", OutingLimitFacts.CountsSql);
    }
}
