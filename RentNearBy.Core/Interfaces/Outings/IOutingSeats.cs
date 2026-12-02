namespace RentNearBy.Core.Interfaces.Outings;

// The ONLY writer of Trips.MemberCount. Both run on the caller's scoped context inside its open transaction, in the same
// transaction as the TripMembers change, after the trip row lock of the one lock order.
public interface IOutingSeats
{
    // ONE conditional UPDATE: MemberCount + 1 while the row is writable and MemberCount < Seats. Returns the new count;
    // null = no seat (or the outing is not writable): the caller rolls back and answers TripFull / the write-gate refusal.
    Task<int?> TakeAsync(Guid tripId, CancellationToken ct = default);

    // ONE conditional UPDATE: MemberCount - 1 while MemberCount > 0. Called only when a member row really left Joined in
    // this transaction. Returns the new count; null = nothing changed.
    Task<int?> GiveBackAsync(Guid tripId, CancellationToken ct = default);

    // GiveBackAsync for many outings in ONE statement (a member's account deletion): MemberCount - 1 on each listed outing
    // while MemberCount > 0. The caller locked the trip rows in id order and ended exactly one Joined row on each of them
    // in this transaction. Returns how many outings moved.
    Task<int> GiveBackEachAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default);
}
