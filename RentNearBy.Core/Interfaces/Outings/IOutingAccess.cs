using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Interfaces.Outings;

// The one gate of "who is the caller to this outing" (OutingAccessMatrix). ONE statement over OutingSql.Visible, VisibleTo,
// NotBlocked and NoBlockWithMembers; block, privacy, hidden and tombstone are already applied, so None always means 404
// TripNotFound. No handler carries its own role check.
public interface IOutingAccess
{
    Task<OutingRole> RoleAsync(Guid me, Guid tripId, CancellationToken ct = default);

    // The role with the facts the page and the CTA need (friend of the owner, visibility, hidden, locked, state).
    Task<OutingAccess> ReadAsync(Guid me, Guid tripId, CancellationToken ct = default);

    Task<bool> CanSeeAsync(Guid me, Guid tripId, CancellationToken ct = default);
}
