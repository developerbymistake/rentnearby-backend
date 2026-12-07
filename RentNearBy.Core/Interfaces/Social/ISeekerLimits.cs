using RentNearBy.Core.Interfaces.Outings;

namespace RentNearBy.Core.Interfaces.Social;

// The seeker's plan numbers and switches (SeekerPlanKeys), with what the limit sheet needs beside them.
// Plans / Events / Rides = OPEN owned outings allowed at one time; FreePlans .. PaidRides = the two catalog values of each key;
// PlanState = an OwnerPlanCardStates value; EndsAt = when the entitlement ends (null on Free).
public sealed record SeekerLimits(
    bool IsPlus,
    bool CanUpgrade,
    int Plans,
    int Events,
    int FriendRequestsPerDay,
    int OpenJoinRequests,
    int NewChatsPerDay,
    bool GenderOnlyTrips,
    bool NearMe,
    bool TravelMode,
    bool ProfileViews,
    bool GroupChat,
    bool PeopleSearch,
    string PlanState,
    DateTime? EndsAt,
    int FreePlans,
    int PaidPlans,
    int FreeEvents,
    int PaidEvents,
    int Rides = 0,
    int FreeRides = 0,
    int PaidRides = 0)
{
    public int Limit(string kind) => kind switch
    {
        RentNearBy.Core.Models.Outings.OutingKinds.Event => Events,
        RentNearBy.Core.Models.Outings.OutingKinds.Ride => Rides,
        _ => Plans,
    };

    public int FreeLimit(string kind) => kind switch
    {
        RentNearBy.Core.Models.Outings.OutingKinds.Event => FreeEvents,
        RentNearBy.Core.Models.Outings.OutingKinds.Ride => FreeRides,
        _ => FreePlans,
    };

    public int PaidLimit(string kind) => kind switch
    {
        RentNearBy.Core.Models.Outings.OutingKinds.Event => PaidEvents,
        RentNearBy.Core.Models.Outings.OutingKinds.Ride => PaidRides,
        _ => PaidPlans,
    };
}

// Scoped. ONE entitlement SQL per request: the first read is kept in a field of the scoped instance (a memo, not a cache),
// so a request never reads the entitlement twice. No Redis copy.
public interface ISeekerLimits
{
    // Creation, women-only and every Plus switch. A held account and an account on hold or paused get the Free numbers.
    Task<SeekerLimits> GetAsync(Guid userId, CancellationToken ct = default);

    // What the lock reconcile keeps open: the plan numbers alone (the social hold is ignored); on hold or paused the numbers
    // of the plan the subscription is held for, so nothing locks until the hold ends as Expired.
    Task<SeekerLimits> GetLockLimitsAsync(Guid userId, CancellationToken ct = default);

    // Pure: the same answer as GetAsync from the head row GET /social/me already read (no further SQL).
    SeekerLimits ComputeFrom(MeHead head);
}
