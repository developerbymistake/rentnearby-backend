using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Infrastructure.Services.Social;

// Scoped: the Seeker plans of the catalog snapshot and the payment switch (both memory caches), read once per request by
// the head read so the pure ComputeFrom needs no await.
public sealed class SeekerPlanInputs(IPlanCatalogCache catalog, IPaymentFeatureReader payment)
{
    public IReadOnlyList<CatalogPlan>? Plans { get; private set; }

    public bool PaymentOn { get; private set; } = true;

    public async Task LoadAsync()
    {
        if (Plans is not null) return;
        var flag = await payment.GetAsync();
        var snapshot = await catalog.GetAsync();
        PaymentOn = flag.Enabled;
        Plans = snapshot.PlansOf(PlanFeatures.Seeker);
    }
}

// What the plan pipeline knows about one seeker (the entitlement part of MeHead).
public sealed record SeekerEntitlement(
    Guid? PlanId, string? Source, string? PlayState, bool PlayAutoRenew, bool InPlayTrial, DateTime? EndsAt, bool EndedRecently, Guid? HeldPlanId)
{
    public static SeekerEntitlement Of(MeHead head) => new(
        head.EntitledPlanId, head.EntitledSource, head.PlayState, head.PlayAutoRenew, head.InPlayTrial, head.PlanEndsAt,
        head.EndedRecently, head.HeldPlanId);
}

// The seeker's numbers from the Seeker plans of the catalog snapshot. ONE entitlement SQL per request (the head read of
// IOutingLimitFacts), kept in this scoped instance; no Redis copy: an entitlement must be right the second after a purchase.
public sealed class SeekerLimitsService(IOutingLimitFacts facts, SeekerPlanInputs inputs) : ISeekerLimits, IFreshSeekerLimits
{
    private readonly Dictionary<Guid, MeHead> _heads = [];

    public async Task<SeekerLimits> GetAsync(Guid userId, CancellationToken ct = default)
        => await HeadOfAsync(userId, fresh: false, ct) is { } head ? ComputeFrom(head) : Unknown(forLock: false);

    public async Task<SeekerLimits> GetLockLimitsAsync(Guid userId, CancellationToken ct = default)
        => await HeadOfAsync(userId, fresh: false, ct) is { } head
            ? Compute(Plans(), SeekerEntitlement.Of(head), inputs.PaymentOn, held: false, forLock: true)
            : Unknown(forLock: true);

    // After a lock was taken (create guard, reconcile): the head is read again, so a plan change that committed while the
    // caller waited is seen. The answers of the rest of the request follow the fresh head.
    public async Task<(SeekerLimits Limits, SeekerLimits LockLimits)> FreshAsync(Guid userId, CancellationToken ct = default)
    {
        if (await HeadOfAsync(userId, fresh: true, ct) is not { } head) return (Unknown(false), Unknown(true));
        return (ComputeFrom(head), Compute(Plans(), SeekerEntitlement.Of(head), inputs.PaymentOn, held: false, forLock: true));
    }

    public void Forget(Guid userId) => _heads.Remove(userId);

    public SeekerLimits ComputeFrom(MeHead head)
    {
        _heads[head.UserId] = head;
        return Compute(Plans(), SeekerEntitlement.Of(head), inputs.PaymentOn, head.OnHold, forLock: false);
    }

    private async Task<MeHead?> HeadOfAsync(Guid userId, bool fresh, CancellationToken ct)
    {
        if (!fresh && _heads.TryGetValue(userId, out var known)) return known;
        var head = await facts.HeadAsync(userId, ct);
        await inputs.LoadAsync();
        if (head is null) _heads.Remove(userId);
        else _heads[userId] = head;
        return head;
    }

    private IReadOnlyList<CatalogPlan> Plans()
        => inputs.Plans ?? throw new InvalidOperationException("Seeker limits need a head read by IOutingLimitFacts.HeadAsync in this request.");

    private SeekerLimits Unknown(bool forLock)
        => Compute(Plans(), new SeekerEntitlement(null, null, null, false, false, null, false, null), inputs.PaymentOn, held: false, forLock);

    // The four-argument form of the first social release (kept for its callers and tests): an entitled row = a subscription.
    public static SeekerLimits Compute(IReadOnlyList<CatalogPlan> plans, Guid? activePlanId, bool paymentOn, bool held)
        => Compute(plans,
            new SeekerEntitlement(activePlanId, activePlanId is null ? null : UserPlanSources.Subscription, null, true, false, null, false, null),
            paymentOn, held, forLock: false);

    // Payment ON: the entitled plan's values, else the default plan's. Payment OFF: every key = max over the enabled Seeker
    // plans, not Plus, no upgrade. A held account gets the Free numbers (creation only); a held Plus member is never asked to
    // buy Plus. forLock: the social hold is ignored and a subscription on hold or paused keeps the values of its plan, so
    // nothing locks until it ends. A missing key reads its Free default.
    public static SeekerLimits Compute(IReadOnlyList<CatalogPlan> plans, SeekerEntitlement e, bool paymentOn, bool held, bool forLock)
    {
        var defaultPlan = plans.FirstOrDefault(p => p.IsDefault);
        var paid = plans.Where(p => p.IsEnabled && !p.IsDefault).ToList();
        var active = e.PlanId is { } id ? plans.FirstOrDefault(p => p.Id == id) : null;
        var isPlus = active is { IsDefault: false };
        var state = OwnerPlanCardStates.Of(paymentOn, isPlus ? e.Source : null, e.PlayState, e.PlayAutoRenew, e.EndedRecently, e.InPlayTrial);

        int Free(string k) => Value(defaultPlan, k);
        int Paid(string k) => paid.Count == 0 ? Free(k) : Math.Max(Free(k), paid.Max(p => Value(p, k)));

        Func<string, int> value;
        bool plus, canUpgrade;
        if (held && !forLock)
        {
            value = Free;
            plus = false;
            canUpgrade = paymentOn && paid.Count > 0 && !isPlus;
        }
        else if (!paymentOn)
        {
            var enabled = plans.Where(p => p.IsEnabled).ToList();
            value = k => enabled.Count == 0 ? SeekerPlanKeys.FreeDefault(k) : enabled.Max(p => Value(p, k));
            plus = false;
            canUpgrade = false;
        }
        else if (active is not null)
        {
            value = k => Value(active, k);
            plus = isPlus;
            canUpgrade = paymentOn && !isPlus && paid.Count > 0;
        }
        else
        {
            var heldPlan = forLock && e.HeldPlanId is { } heldId ? plans.FirstOrDefault(p => p.Id == heldId) : null;
            value = k => Value(heldPlan ?? defaultPlan, k);
            plus = false;
            canUpgrade = paymentOn && paid.Count > 0;
        }

        return new SeekerLimits(
            plus, canUpgrade,
            value(SeekerPlanKeys.Plans), value(SeekerPlanKeys.Events), value(SeekerPlanKeys.FriendRequestsPerDay),
            value(SeekerPlanKeys.OpenJoinRequests), value(SeekerPlanKeys.NewChatsPerDay),
            value(SeekerPlanKeys.GenderOnlyTrips) > 0, value(SeekerPlanKeys.NearMe) > 0, value(SeekerPlanKeys.TravelMode) > 0,
            value(SeekerPlanKeys.ProfileViews) > 0, value(SeekerPlanKeys.GroupChat) > 0, value(SeekerPlanKeys.PeopleSearch) > 0,
            state, isPlus ? e.EndsAt : null,
            Free(SeekerPlanKeys.Plans), Paid(SeekerPlanKeys.Plans), Free(SeekerPlanKeys.Events), Paid(SeekerPlanKeys.Events),
            value(SeekerPlanKeys.Rides), Free(SeekerPlanKeys.Rides), Paid(SeekerPlanKeys.Rides));
    }

    private static int Value(CatalogPlan? plan, string key)
        => plan != null && plan.Features.TryGetValue(key, out var v) ? v : SeekerPlanKeys.FreeDefault(key);
}
