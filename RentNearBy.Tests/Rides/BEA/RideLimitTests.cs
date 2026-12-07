using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Explore;

namespace RentNearBy.Tests.Rides.BEA;

// Lane BE-A: the ride limit (SeekerRides, Free 3 / Plus 6) with its own count and its own error, for every plan state
// (PLAN 3 STATES rule: free, Plus and its live states, on hold / paused, ended), exactly as an event.
public class RideLimitTests
{
    private static readonly DateTime Ends = new(2026, 12, 20, 18, 30, 0, DateTimeKind.Utc);

    private static CatalogPlan Plan(Guid id, bool isDefault, Func<string, int> value)
    {
        var features = SeekerPlanKeys.All.ToDictionary(k => k, value);
        return new CatalogPlan(id, PlanFeatures.Seeker, isDefault ? SeekerPlanSeed.FreeCode : SeekerPlanSeed.PlusCode, isDefault ? "Free" : SeekerPlanSeed.PlusName,
            null, isDefault, true, 0, isDefault ? 0 : 1, features, PlanFeatureValues.From(features), Array.Empty<CatalogPrice>(),
            isDefault ? null : SeekerPlanSeed.PlayProductId);
    }

    private static readonly IReadOnlyList<CatalogPlan> Catalog =
        [Plan(SeekerPlanSeed.FreePlanId, true, SeekerPlanKeys.FreeDefault), Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault)];

    private static SeekerEntitlement None(string? playState = null, bool endedRecently = false, Guid? heldPlan = null)
        => new(null, null, playState, false, false, null, endedRecently, heldPlan);

    private static SeekerEntitlement Entitled(string source, string? playState, bool autoRenew, bool trial)
        => new(SeekerPlanSeed.PlusPlanId, source, playState, autoRenew, trial, Ends, false, null);

    private static OwnerCounts Rides(int open, int locked = 0, int openEvents = 0, int openPlans = 0)
        => new(openPlans, 0, openEvents, 0, false, 0, OpenRides: open, LockedRides: locked);

    [Fact]
    public void Seed_is_free_3_plus_6()
        => Assert.Equal((3, 6), (SeekerPlanKeys.FreeDefault(SeekerPlanKeys.Rides), SeekerPlanKeys.PlusDefault(SeekerPlanKeys.Rides)));

    [Fact]
    public void Each_kind_has_its_own_limit_error()
    {
        Assert.Equal(SocialErrorTypes.PlanLimitReached, OutingLimitGuard.LimitType(OutingKinds.Plan));
        Assert.Equal(SocialErrorTypes.EventLimitReached, OutingLimitGuard.LimitType(OutingKinds.Event));
        Assert.Equal(SocialErrorTypes.RideLimitReached, OutingLimitGuard.LimitType(OutingKinds.Ride));
        Assert.Equal(409, SocialErrorTypes.StatusOf(SocialErrorTypes.RideLimitReached));
        Assert.True(SocialErrorTypes.IsCap(SocialErrorTypes.RideLimitReached));
    }

    // State 1: never subscribed. Three open rides, the fourth is refused with LimitData kind "ride".
    [Fact]
    public void Free_allows_three_open_rides_and_refuses_the_fourth()
    {
        var free = SeekerLimitsService.Compute(Catalog, None(), paymentOn: true, held: false, forLock: false);
        Assert.Equal(OwnerPlanCardStates.Free, free.PlanState);
        Assert.Null(OutingLimitGuard.Refusal(OutingKinds.Ride, free, Rides(0)));
        Assert.Null(OutingLimitGuard.Refusal(OutingKinds.Ride, free, Rides(2)));

        var refused = OutingLimitGuard.Refusal(OutingKinds.Ride, free, Rides(3, locked: 2))!;
        Assert.Equal(SocialErrorTypes.RideLimitReached, refused.ErrorType);
        var data = Assert.IsType<LimitData>(refused.Data);
        Assert.Equal(OutingKinds.WireRide, data.Kind);
        Assert.Equal((3, 3, 2, 3, 6), (data.Limit, data.Used, data.Locked, data.FreeLimit, data.PaidLimit));
        Assert.True(data.CanUpgrade);
        Assert.Equal(OwnerPlanCardStates.Free, data.PlanState);
    }

    [Fact]
    public void Plans_and_events_never_use_the_ride_count()
    {
        var free = SeekerLimitsService.Compute(Catalog, None(), paymentOn: true, held: false, forLock: false);
        Assert.Null(OutingLimitGuard.Refusal(OutingKinds.Ride, free, Rides(0, openEvents: 3, openPlans: 3)));
        Assert.Null(OutingLimitGuard.Refusal(OutingKinds.Event, free, Rides(3)));
        Assert.Null(OutingLimitGuard.Refusal(OutingKinds.Plan, free, Rides(3)));
        Assert.Equal(SocialErrorTypes.EventLimitReached, OutingLimitGuard.Refusal(OutingKinds.Event, free, Rides(0, openEvents: 3))!.ErrorType);
        Assert.Equal(SocialErrorTypes.PlanLimitReached, OutingLimitGuard.Refusal(OutingKinds.Plan, free, Rides(0, openPlans: 3))!.ErrorType);
    }

    // States 2, 3, 4, 5, 13: every entitled state creates up to 6 rides.
    [Theory]
    [InlineData(UserPlanSources.Subscription, PlayStates.Active, true, false, OwnerPlanCardStates.Plus)]
    [InlineData(UserPlanSources.Subscription, PlayStates.Active, true, true, OwnerPlanCardStates.Trial)]
    [InlineData(UserPlanSources.Trial, null, false, false, OwnerPlanCardStates.Trial)]
    [InlineData(UserPlanSources.Subscription, PlayStates.Canceled, false, false, OwnerPlanCardStates.Cancelled)]
    [InlineData(UserPlanSources.Subscription, PlayStates.InGracePeriod, true, false, OwnerPlanCardStates.Grace)]
    [InlineData(UserPlanSources.AdminGrant, null, false, false, OwnerPlanCardStates.AdminGrant)]
    public void Every_entitled_state_creates_up_to_six_rides(string source, string? playState, bool autoRenew, bool trial, string state)
    {
        var l = SeekerLimitsService.Compute(Catalog, Entitled(source, playState, autoRenew, trial), paymentOn: true, held: false, forLock: false);
        Assert.Equal(state, l.PlanState);
        Assert.Equal((6, 3, 6), (l.Rides, l.FreeRides, l.PaidRides));
        Assert.Null(OutingLimitGuard.Refusal(OutingKinds.Ride, l, Rides(5)));
        var refused = OutingLimitGuard.Refusal(OutingKinds.Ride, l, Rides(6))!;
        Assert.Equal(SocialErrorTypes.RideLimitReached, refused.ErrorType);
        Assert.False(((LimitData)refused.Data).CanUpgrade);
        // Lock numbers of an entitled state: nothing locks.
        Assert.Equal(6, SeekerLimitsService.Compute(Catalog, Entitled(source, playState, autoRenew, trial), true, false, forLock: true).Rides);
    }

    // States 6 and 7: on hold and paused create on Free (3), but keep 6 for the lock (nothing locks).
    [Theory]
    [InlineData(PlayStates.OnHold)]
    [InlineData(PlayStates.Paused)]
    public void On_hold_and_paused_create_three_rides_and_lock_nothing(string playState)
    {
        var held = None(playState, heldPlan: SeekerPlanSeed.PlusPlanId);
        var create = SeekerLimitsService.Compute(Catalog, held, paymentOn: true, held: false, forLock: false);
        Assert.Equal(OwnerPlanCardStates.OnHold, create.PlanState);
        Assert.Equal(3, create.Rides);
        Assert.Equal(SocialErrorTypes.RideLimitReached, OutingLimitGuard.Refusal(OutingKinds.Ride, create, Rides(3))!.ErrorType);
        Assert.Equal(6, SeekerLimitsService.Compute(Catalog, held, paymentOn: true, held: false, forLock: true).Rides);
    }

    // States 8, 11 and 12: ended, expired and pending are Free for create and lock.
    [Theory]
    [InlineData(PlayStates.Expired, true, OwnerPlanCardStates.Ended)]
    [InlineData(PlayStates.Expired, false, OwnerPlanCardStates.Free)]
    [InlineData(PlayStates.Pending, false, OwnerPlanCardStates.Free)]
    public void Ended_expired_and_pending_are_three_rides(string playState, bool endedRecently, string state)
    {
        var e = None(playState, endedRecently);
        var l = SeekerLimitsService.Compute(Catalog, e, paymentOn: true, held: false, forLock: false);
        Assert.Equal(state, l.PlanState);
        Assert.Equal(3, l.Rides);
        Assert.Equal(3, SeekerLimitsService.Compute(Catalog, e, paymentOn: true, held: false, forLock: true).Rides);
        Assert.Null(OutingLimitGuard.Refusal(OutingKinds.Ride, l, Rides(2)));
        Assert.NotNull(OutingLimitGuard.Refusal(OutingKinds.Ride, l, Rides(3)));
    }

    // State 14: payment off gives the highest number, no Plus.
    [Fact]
    public void Payment_off_gives_six_rides()
    {
        var l = SeekerLimitsService.Compute(Catalog, None(), paymentOn: false, held: false, forLock: false);
        Assert.Equal(OwnerPlanCardStates.PaymentOff, l.PlanState);
        Assert.Equal(6, l.Rides);
        Assert.False(((LimitData)OutingLimitGuard.Refusal(OutingKinds.Ride, l, Rides(6))!.Data).CanUpgrade);
    }

    [Fact]
    public void A_social_hold_creates_on_free_but_keeps_the_lock_numbers()
    {
        var e = Entitled(UserPlanSources.Subscription, PlayStates.Active, true, false);
        Assert.Equal(3, SeekerLimitsService.Compute(Catalog, e, paymentOn: true, held: true, forLock: false).Rides);
        Assert.Equal(6, SeekerLimitsService.Compute(Catalog, e, paymentOn: true, held: true, forLock: true).Rides);
    }

    [Fact]
    public void Women_only_still_needs_plus_before_any_ride_count()
    {
        // The guard asks the key before the count (same order as plan and event).
        var src = File.ReadAllText(Path.Combine(ExploreRouteTests.Root(), "RentNearBy.Infrastructure", "Services", "Outings", "OutingLimitGuard.cs"));
        Assert.True(src.IndexOf("NeedsPlus(joinGender)", StringComparison.Ordinal) < src.IndexOf("ReadCountsAsync", StringComparison.Ordinal));
        Assert.True(OutingGenderRule.NeedsPlus(JoinGenders.Women));
    }

    // Point 19: a man is refused women-only even with Plus, with the same refusal a plan and an event get (kind-free rule).
    [Fact]
    public void A_man_never_creates_a_women_only_ride_even_with_plus()
    {
        var refusal = OutingGenderRule.Refusal(JoinGenders.Women, SocialGenders.Male, hasPlus: true);
        Assert.NotNull(refusal);
        Assert.Null(OutingGenderRule.Refusal(JoinGenders.Women, SocialGenders.Female, hasPlus: true));
        var src = File.ReadAllText(Path.Combine(ExploreRouteTests.Root(), "RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"));
        Assert.True(src.IndexOf("OutingGenderRule.Refusal(r.JoinGender!", StringComparison.Ordinal)
                    < src.IndexOf("var placeError = kind switch", StringComparison.Ordinal));
    }

    [Fact]
    public void Lifecycle_purchase_and_admin_count_rides()
    {
        string Read(params string[] p) => File.ReadAllText(Path.Combine([ExploreRouteTests.Root(), .. p]));
        Assert.Contains("counts.OpenRides - Free(SeekerPlanKeys.Rides)", Read("RentNearBy.Infrastructure", "Services", "PlanLifecycleService.cs"));
        Assert.Contains("SeekerPlanCopy.Ended(counts.LockedPlans, counts.LockedEvents, counts.LockedRides)",
            Read("RentNearBy.Infrastructure", "Services", "PlanPurchaseService.cs"));
        var admin = Read("RentNearBy.Api", "Handlers", "AdminUserPlanHandlers.cs");
        Assert.Contains("OpenRides = outings.OpenRides", admin);
        Assert.Contains("LockedRides = outings.LockedRides", admin);
        Assert.Contains("FreeRides = limits.FreeRides", Read("RentNearBy.Infrastructure", "Services", "Outings", "OutingReader.cs"));
    }

    [Fact]
    public void Plus_ended_copy_names_locked_rides()
        => Assert.Equal("Plus ended. 1 plan and 2 rides are locked. Subscribe again to unlock them, or delete some.",
            SeekerPlanCopy.Ended(1, 0, 2));
}
