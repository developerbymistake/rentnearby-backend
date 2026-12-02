using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Infrastructure.Services.TaxiRequests;

// OutingWriteGate for the taxi and stay writes of the owner (new taxi request, new stay enquiry, travel details): a locked,
// hidden, completed or deleted outing takes none. The trip row is the one the caller already read (under its lock when it
// guards the insert). Only the owner reaches these routes, so a locked row answers ItemLockedByPlan with the limit data.
public static class TaxiOutingGate
{
    public static async Task<TaxiRequestError?> RefusalAsync(Trip trip, Guid ownerId, ISeekerLimits? limits, CancellationToken ct)
    {
        var type = OutingWriteGate.Refusal(trip.State, trip.LockedAt, trip.HiddenByAdminAt, isOwner: true);
        if (type is null) return null;
        object? data = null;
        if (type == SocialErrorTypes.ItemLockedByPlan && limits is not null)
            data = OutingLockRules.LockedData(trip.Kind, await limits.GetAsync(ownerId, ct));
        return TaxiRequestCreateRules.Error(SocialErrorTypes.StatusOf(type), type, SocialErrorTypes.MessageOf(type), data);
    }
}
