namespace RentNearBy.Core.Interfaces.Outings;

public sealed record OutingLockResult(int Locked, int Unlocked, int LockedPlans, int LockedEvents, int LockedRides = 0)
{
    public static readonly OutingLockResult None = new(0, 0, 0, 0);

    public bool Changed => Locked + Unlocked > 0;
}

// The ONLY writer of Trips.LockedAt. Locks are sticky (deleting or completing never unlocks); unlock is bounded
// (at most paidLimit - open rows per kind, newest first), so open <= limit holds after every transition.
public interface IOutingLockReconcile
{
    // Requires the caller's open transaction and the caller holding the Users row lock (FOR NO KEY UPDATE) of userId.
    // Lock order: Users row -> trip-slots advisory -> Trips rows. Idempotent. Closes Waiting join requests of newly locked rows.
    Task<OutingLockResult> ApplyAsync(Guid userId, CancellationToken ct = default);

    // Outside a transaction: decides without locks, opens its own transaction only on drift. Never throws.
    Task EnsureAsync(Guid userId, CancellationToken ct = default);

    // Admin plan edit and the payment switch: every Seeker with outings, 200 owners per batch, paced.
    Task ReconcileAllAsync(CancellationToken ct = default);
}
