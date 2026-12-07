using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Outings.Limits;

// Seeker numbers from the Seeker plans for every state of the subscription (04 section 2): creation limits, the women-only
// key, the plan state on the wire and the lock limits with the hold / pause shield.
public class SeekerLimitsTests
{
    private static readonly DateTime Ends = new(2026, 12, 20, 18, 30, 0, DateTimeKind.Utc);

    private static CatalogPlan Plan(Guid id, bool isDefault, Func<string, int> value, bool enabled = true, IEnumerable<string>? keys = null)
    {
        var features = (keys ?? SeekerPlanKeys.All).ToDictionary(k => k, value);
        return new CatalogPlan(id, PlanFeatures.Seeker, isDefault ? SeekerPlanSeed.FreeCode : SeekerPlanSeed.PlusCode, isDefault ? "Free" : SeekerPlanSeed.PlusName,
            null, isDefault, enabled, 0, isDefault ? 0 : 1, features, PlanFeatureValues.From(features), Array.Empty<CatalogPrice>(),
            isDefault ? null : SeekerPlanSeed.PlayProductId);
    }

    private static readonly CatalogPlan Free = Plan(SeekerPlanSeed.FreePlanId, true, SeekerPlanKeys.FreeDefault);
    private static readonly CatalogPlan Plus = Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault);
    private static readonly IReadOnlyList<CatalogPlan> Catalog = [Free, Plus];

    private static SeekerEntitlement None(string? playState = null, bool endedRecently = false, Guid? heldPlan = null)
        => new(null, null, playState, false, false, null, endedRecently, heldPlan);

    private static SeekerEntitlement Entitled(string source = UserPlanSources.Subscription, string? playState = PlayStates.Active,
        bool autoRenew = true, bool trial = false)
        => new(SeekerPlanSeed.PlusPlanId, source, playState, autoRenew, trial, Ends, false, null);

    private static SeekerLimits Create(SeekerEntitlement e, bool paymentOn = true, bool held = false)
        => SeekerLimitsService.Compute(Catalog, e, paymentOn, held, forLock: false);

    private static SeekerLimits Lock(SeekerEntitlement e, bool paymentOn = true)
        => SeekerLimitsService.Compute(Catalog, e, paymentOn, held: false, forLock: true);

    private static void AssertFree(SeekerLimits l)
    {
        Assert.Equal((3, 3, 3, 2, 3, 3), (l.Plans, l.Events, l.Rides, l.FriendRequestsPerDay, l.OpenJoinRequests, l.NewChatsPerDay));
        Assert.Equal((false, false, false, false, false), (l.GenderOnlyTrips, l.NearMe, l.TravelMode, l.ProfileViews, l.GroupChat));
        Assert.False(l.IsPlus);
    }

    private static void AssertPaid(SeekerLimits l)
    {
        Assert.Equal((6, 6, 6, 10, 10, 10), (l.Plans, l.Events, l.Rides, l.FriendRequestsPerDay, l.OpenJoinRequests, l.NewChatsPerDay));
        Assert.Equal((true, true, true, true, true), (l.GenderOnlyTrips, l.NearMe, l.TravelMode, l.ProfileViews, l.GroupChat));
    }

    private static void AssertCatalogValues(SeekerLimits l)
        => Assert.Equal((3, 6, 3, 6, 3, 6), (l.FreePlans, l.PaidPlans, l.FreeEvents, l.PaidEvents, l.FreeRides, l.PaidRides));

    // State 1.
    [Fact]
    public void Never_subscribed_is_free_and_can_upgrade()
    {
        var l = Create(None());
        AssertFree(l);
        AssertCatalogValues(l);
        Assert.True(l.CanUpgrade);
        Assert.Equal(OwnerPlanCardStates.Free, l.PlanState);
        Assert.Null(l.EndsAt);
        AssertFree(Lock(None()));
    }

    // States 2, 3, 4, 5, 13.
    [Theory]
    [InlineData(UserPlanSources.Subscription, PlayStates.Active, true, false, OwnerPlanCardStates.Plus)]
    [InlineData(UserPlanSources.Subscription, PlayStates.Active, true, true, OwnerPlanCardStates.Trial)]
    [InlineData(UserPlanSources.Trial, null, false, false, OwnerPlanCardStates.Trial)]
    [InlineData(UserPlanSources.Subscription, PlayStates.Canceled, false, false, OwnerPlanCardStates.Cancelled)]
    [InlineData(UserPlanSources.Subscription, PlayStates.Active, false, false, OwnerPlanCardStates.Cancelled)]
    [InlineData(UserPlanSources.Subscription, PlayStates.InGracePeriod, true, false, OwnerPlanCardStates.Grace)]
    [InlineData(UserPlanSources.AdminGrant, null, false, false, OwnerPlanCardStates.AdminGrant)]
    public void Every_entitled_state_gets_the_paid_numbers(string source, string? playState, bool autoRenew, bool trial, string state)
    {
        var l = Create(Entitled(source, playState, autoRenew, trial));
        AssertPaid(l);
        AssertCatalogValues(l);
        Assert.True(l.IsPlus);
        Assert.False(l.CanUpgrade);
        Assert.Equal(state, l.PlanState);
        Assert.Equal(Ends, l.EndsAt);
        AssertPaid(Lock(Entitled(source, playState, autoRenew, trial)));
    }

    // States 6 and 7: creation is Free, the lock limits are the held plan's (shield).
    [Theory]
    [InlineData(PlayStates.OnHold)]
    [InlineData(PlayStates.Paused)]
    public void On_hold_and_paused_create_on_free_and_lock_nothing(string playState)
    {
        var held = None(playState, heldPlan: SeekerPlanSeed.PlusPlanId);
        var create = Create(held);
        AssertFree(create);
        Assert.Equal(OwnerPlanCardStates.OnHold, create.PlanState);
        Assert.True(create.CanUpgrade);
        Assert.Null(create.EndsAt);

        var keep = Lock(held);
        AssertPaid(keep);
        Assert.False(keep.IsPlus);
        Assert.Equal(OwnerPlanCardStates.OnHold, keep.PlanState);
    }

    // State 8 and 11: the shield is gone with the hold.
    [Fact]
    public void Ended_is_free_for_creation_and_for_locks()
    {
        var ended = None(PlayStates.Expired, endedRecently: true);
        Assert.Equal(OwnerPlanCardStates.Ended, Create(ended).PlanState);
        AssertFree(Create(ended));
        AssertFree(Lock(ended));
        Assert.Equal(OwnerPlanCardStates.Free, Create(None(PlayStates.Expired)).PlanState);
    }

    // State 12: a pending purchase grants nothing.
    [Fact]
    public void Pending_is_free()
    {
        AssertFree(Create(None(PlayStates.Pending)));
        AssertFree(Lock(None(PlayStates.Pending)));
        Assert.Equal(OwnerPlanCardStates.Free, Create(None(PlayStates.Pending)).PlanState);
    }

    // State 14.
    [Fact]
    public void Payment_off_gives_everyone_the_highest_numbers_without_plus()
    {
        foreach (var l in new[] { Create(None(), paymentOn: false), Lock(None(), paymentOn: false), Create(None(), paymentOn: false, held: false) })
        {
            AssertPaid(l);
            Assert.False(l.IsPlus);
            Assert.False(l.CanUpgrade);
            Assert.Equal(OwnerPlanCardStates.PaymentOff, l.PlanState);
        }
    }

    [Fact]
    public void A_social_hold_gives_the_free_numbers_for_creation_but_never_moves_the_locks()
    {
        var l = Create(Entitled(), held: true);
        AssertFree(l);
        Assert.False(l.CanUpgrade);                    // he already has Plus: never asked to buy it
        Assert.Equal(OwnerPlanCardStates.Plus, l.PlanState);
        AssertPaid(Lock(Entitled()));
        Assert.True(Create(None(), held: true).CanUpgrade);
    }

    [Fact]
    public void The_four_argument_form_keeps_its_answers()
    {
        AssertFree(SeekerLimitsService.Compute(Catalog, null, paymentOn: true, held: false));
        var plus = SeekerLimitsService.Compute(Catalog, SeekerPlanSeed.PlusPlanId, paymentOn: true, held: false);
        AssertPaid(plus);
        Assert.True(plus.IsPlus);
        AssertPaid(SeekerLimitsService.Compute(Catalog, null, paymentOn: false, held: false));
        AssertFree(SeekerLimitsService.Compute(Catalog, SeekerPlanSeed.PlusPlanId, paymentOn: true, held: true));
        Assert.True(SeekerLimitsService.Compute(Catalog, SeekerPlanSeed.FreePlanId, paymentOn: true, held: true).CanUpgrade);
    }

    [Fact]
    public void Missing_key_reads_its_free_default()
    {
        var partial = Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault, keys: [SeekerPlanKeys.Plans]);
        var l = SeekerLimitsService.Compute([Free, partial], SeekerPlanSeed.PlusPlanId, paymentOn: true, held: false);
        Assert.Equal(6, l.Plans);
        Assert.Equal(SeekerPlanKeys.FreeDefault(SeekerPlanKeys.Events), l.Events);
        Assert.False(l.NearMe);
        Assert.Equal((6, 3), (l.PaidPlans, l.PaidEvents));
    }

    [Fact]
    public void No_seeker_plans_at_all_reads_the_free_defaults()
    {
        var l = SeekerLimitsService.Compute([], null, paymentOn: true, held: false);
        AssertFree(l);
        Assert.False(l.CanUpgrade);
        Assert.Equal((3, 3, 3, 3), (l.FreePlans, l.PaidPlans, l.FreeEvents, l.PaidEvents));
    }

    [Fact]
    public void A_disabled_paid_plan_cannot_be_bought_but_its_holder_keeps_it()
    {
        var disabled = Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault, enabled: false);
        Assert.False(SeekerLimitsService.Compute([Free, disabled], null, paymentOn: true, held: false).CanUpgrade);
        AssertPaid(SeekerLimitsService.Compute([Free, disabled], SeekerPlanSeed.PlusPlanId, paymentOn: true, held: false));
    }

    [Fact]
    public void An_entitled_row_of_an_unknown_plan_reads_as_free()
    {
        var e = new SeekerEntitlement(Guid.NewGuid(), UserPlanSources.Subscription, PlayStates.Active, true, false, Ends, false, null);
        var l = Create(e);
        AssertFree(l);
        Assert.Null(l.EndsAt);
    }

    [Fact]
    public void Entitlement_is_taken_from_the_head_field_by_field()
    {
        var head = new MeHead(Guid.NewGuid(), "Neha", "Bakhli#1", null, Ends.AddYears(-1), 0, null, SeekerPlanSeed.PlusPlanId,
            UserPlanSources.Subscription, PlayStates.Canceled, false, false, Ends, false, null, null, Ends.AddDays(-5));
        var e = SeekerEntitlement.Of(head);
        Assert.Equal(new SeekerEntitlement(SeekerPlanSeed.PlusPlanId, UserPlanSources.Subscription, PlayStates.Canceled, false, false, Ends, false, null), e);
        Assert.Equal(OwnerPlanCardStates.Cancelled, Create(e).PlanState);
    }

    [Fact]
    public void Seed_numbers_and_the_one_price()
    {
        Assert.Equal((3, 6), (SeekerPlanKeys.FreeDefault(SeekerPlanKeys.Plans), SeekerPlanKeys.PlusDefault(SeekerPlanKeys.Plans)));
        Assert.Equal((3, 6), (SeekerPlanKeys.FreeDefault(SeekerPlanKeys.Events), SeekerPlanKeys.PlusDefault(SeekerPlanKeys.Events)));
        Assert.Equal(200, SeekerPlanSeed.Price1m);
        Assert.Equal("cycle-1m", SeekerPlanSeed.PlayBasePlanId);
        Assert.Equal("seeker_plus", SeekerPlanSeed.PlayProductId);
        Assert.Equal(PlanFeatures.Seeker, UserRoles.PlanFeatureOf(UserRoles.SeekerId));
        Assert.DoesNotContain(PlanFeatures.Seeker, PlanFeatures.All);
        Assert.Contains(PlanFeatures.Seeker, PlanFeatures.Purchasable);
    }
}
