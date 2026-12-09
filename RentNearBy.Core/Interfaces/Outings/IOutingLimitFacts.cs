using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;

namespace RentNearBy.Core.Interfaces.Outings;

// Statement 1 of GET /social/me: the user head, the hold, the entitlement inputs and the profile row, in ONE SQL.
// Profile null = the social onboarding is not done. Times are UTC; ServerNow is the database clock.
public sealed record MeHead(
    Guid UserId,
    string? Name,
    string? Username,
    string? PhotoUrl,
    DateTime AccountCreatedAt,
    int CompletedTripsCount,
    DateTime? FriendRequestsHeldUntil,
    Guid? EntitledPlanId,
    string? EntitledSource,
    string? PlayState,
    bool PlayAutoRenew,
    bool InPlayTrial,
    DateTime? PlanEndsAt,
    bool EndedRecently,
    Guid? HeldPlanId,
    UserProfile? Profile,
    DateTime ServerNow,
    string FaceStatus = FaceStatuses.None,
    int PhotoCount = 0)
{
    public bool OnHold => FriendRequestsHeldUntil is { } until && until > ServerNow;
}

// Statement 2 of GET /social/me: index-only over ix_trips_owner_active plus the requester's Waiting rows.
// Open = active and not locked (counts toward the limit); Locked = active and locked.
public sealed record OwnerCounts(
    int OpenPlans,
    int LockedPlans,
    int OpenEvents,
    int LockedEvents,
    bool HasOpenWomenOnly,
    int OpenJoinRequests,
    int OpenRides = 0,
    int LockedRides = 0)
{
    public static readonly OwnerCounts Zero = new(0, 0, 0, 0, false, 0);

    public int Open(string kind) => kind switch
    {
        RentNearBy.Core.Models.Outings.OutingKinds.Event => OpenEvents,
        RentNearBy.Core.Models.Outings.OutingKinds.Ride => OpenRides,
        _ => OpenPlans,
    };

    public int Locked(string kind) => kind switch
    {
        RentNearBy.Core.Models.Outings.OutingKinds.Event => LockedEvents,
        RentNearBy.Core.Models.Outings.OutingKinds.Ride => LockedRides,
        _ => LockedPlans,
    };
}

// The two cheap reads every limit, usage and lock decision is made from. No cache: an entitlement must be right the second
// after a purchase.
public interface IOutingLimitFacts
{
    // Null = no such user.
    Task<MeHead?> HeadAsync(Guid userId, CancellationToken ct = default);

    Task<OwnerCounts> CountsAsync(Guid userId, CancellationToken ct = default);
}
