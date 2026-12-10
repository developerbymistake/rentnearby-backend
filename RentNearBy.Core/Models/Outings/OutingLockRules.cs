using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Owner;

namespace RentNearBy.Core.Models.Outings;

// Pure rules around the subscription lock: the write allow-list of the gate, the owner lock key, the lock reason an owner
// reads and the cheap drift test GET /social/me runs on its two statements.
public static class OutingLockRules
{
    public const int SweepOwnersPerTick = 2000;
    public const int ReconcileBatch = 200;
    public static readonly TimeSpan ReconcilePause = TimeSpan.FromSeconds(1);

    // The advisory key every create and every reconcile of one owner takes first (same text as the old trip slot key, so a
    // caller that still takes that one serialises with these).
    public static string OwnerLockKey(Guid userId) => $"trip:slots:{userId:D}";

    // Writes a locked, hidden or finished outing still takes: read verbs, delete, leave, remove or uninvite a member and the
    // money settling between travellers.
    public static bool WriteAllowed(string method, string? routePattern)
    {
        if (IsRead(method)) return true;
        var p = (routePattern ?? string.Empty).TrimEnd('/');
        var delete = string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase);
        if (delete && (p.EndsWith("/trips/{id:guid}", StringComparison.Ordinal)
                       || p.EndsWith("/members/{userId:guid}", StringComparison.Ordinal)
                       || p.EndsWith("/invites/{userId:guid}", StringComparison.Ordinal)))
            return true;
        return p.EndsWith("/leave", StringComparison.Ordinal) || p.Contains("/payments/", StringComparison.Ordinal);
    }

    // A COMPLETED outing (not locked, not hidden) still takes what belongs to the time after a trip: its expenses, the
    // idempotent complete, mute and a problem report. Everything else answers TripCompleted.
    public static bool FinishedWriteAllowed(string? routePattern)
    {
        var p = (routePattern ?? string.Empty).TrimEnd('/');
        return p.Contains("/expenses", StringComparison.Ordinal)
               || p.Contains("/expense-requests", StringComparison.Ordinal)
               || p.EndsWith("/complete", StringComparison.Ordinal)
               || p.EndsWith("/mute", StringComparison.Ordinal)
               || p.EndsWith("/problems", StringComparison.Ordinal);
    }

    public static bool IsRead(string method)
        => string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
           || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)
           || string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase);

    // The owner holds the paid values now: a locked row may come back (bounded).
    public static bool Entitled(string planState) => planState is OwnerPlanCardStates.Trial or OwnerPlanCardStates.Plus
        or OwnerPlanCardStates.Cancelled or OwnerPlanCardStates.Grace or OwnerPlanCardStates.AdminGrant or OwnerPlanCardStates.PaymentOff;

    // On hold or paused: Free numbers for creation, nothing locks, nothing unlocks.
    public static bool Shielded(string planState) => planState == OwnerPlanCardStates.OnHold;

    // plan = subscribe again to unlock; overLimit = entitled but above the paid limit: delete one to unlock this one.
    public static string ReasonOf(string planState) => Entitled(planState) ? OutingLockReasons.OverLimit : OutingLockReasons.Plan;

    public static object LockedData(string kind, SeekerLimits limits) => new
    {
        kind = OutingKinds.ToWire(kind),
        canUpgrade = limits.CanUpgrade,
        planState = limits.PlanState,
        lockReason = ReasonOf(limits.PlanState),
    };

    public static LockedItemsFacts Facts(SeekerLimits limits) => new(limits.FreePlans, limits.FreeEvents, ReasonOf(limits.PlanState), limits.FreeRides);

    // The pre-filter of GET /social/me (no SQL): true = call IOutingLockReconcile.EnsureAsync, which decides exactly.
    public static bool Drifted(OwnerCounts counts, SeekerLimits limits)
    {
        var entitled = Entitled(limits.PlanState);
        var keepsPaid = entitled || Shielded(limits.PlanState);
        foreach (var kind in OutingKinds.All)
        {
            var paid = Math.Max(limits.PaidLimit(kind), limits.Limit(kind));
            var allowed = keepsPaid ? paid : limits.FreeLimit(kind);
            if (counts.Open(kind) > allowed) return true;
            if (entitled && counts.Locked(kind) > 0 && counts.Open(kind) < paid) return true;
        }
        return counts.HasOpenWomenOnly && !keepsPaid && !limits.GenderOnlyTrips;
    }
}

public sealed record LockedItemsFacts(int FreePlans, int FreeEvents, string LockReason, int FreeRides = 0);
