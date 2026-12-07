namespace RentNearBy.Core.Models.Outings;

// One ACTIVE owned outing as the lock reconcile sees it. WomenOnly = JoinGender needs the Plus key.
public sealed record OutingLockRow(Guid Id, string Kind, DateTime CreatedAt, bool WomenOnly, bool Locked);

// What the reconcile writes. Both lists hold only rows whose stored value differs from the target, so a second run is empty.
public sealed record OutingLockTargets(IReadOnlyList<Guid> Lock, IReadOnlyList<Guid> Unlock, int LockedPlans, int LockedEvents, int LockedRides = 0)
{
    public static readonly OutingLockTargets None = new([], [], 0, 0);

    public bool Changed => Lock.Count + Unlock.Count > 0;
}

// The lock rule as a pure choice (ARCHITECTURE 7, C9). Per kind: an open women-only outing without the key locks; of the other
// open outings the newest `limit` (CreatedAt DESC, Id DESC) stay open and the older ones lock. Locks are sticky: a locked row
// comes back ONLY when the owner is entitled, and then at most `limit - open` rows per kind, newest first. So open <= limit
// holds after every run, whatever was created while the rows were locked.
public static class OutingLockChoice
{
    public static OutingLockTargets Choose(
        IReadOnlyList<OutingLockRow> openRows, IReadOnlyList<OutingLockRow> lockedRows,
        int planLimit, int eventLimit, bool genderOnlyAllowed, bool entitledNow, int rideLimit = 0)
    {
        var toLock = new List<Guid>();
        var toUnlock = new List<Guid>();
        var lockedPlans = ForKind(OutingKinds.Plan, planLimit);
        var lockedEvents = ForKind(OutingKinds.Event, eventLimit);
        var lockedRides = ForKind(OutingKinds.Ride, rideLimit);
        return new OutingLockTargets(toLock, toUnlock, lockedPlans, lockedEvents, lockedRides);

        int ForKind(string kind, int limit)
        {
            var cap = Math.Max(0, limit);
            var open = openRows.Where(r => r.Kind == kind && !r.Locked).ToList();
            var locked = lockedRows.Where(r => r.Kind == kind && r.Locked).ToList();

            var refused = open.Where(r => r.WomenOnly && !genderOnlyAllowed).ToList();
            var ranked = Newest(open.Where(r => genderOnlyAllowed || !r.WomenOnly)).ToList();
            var excess = ranked.Skip(cap).ToList();
            toLock.AddRange(refused.Select(r => r.Id));
            toLock.AddRange(excess.Select(r => r.Id));

            var stayOpen = ranked.Count - excess.Count;
            var back = entitledNow
                ? Newest(locked.Where(r => genderOnlyAllowed || !r.WomenOnly)).Take(Math.Max(0, cap - stayOpen)).ToList()
                : [];
            toUnlock.AddRange(back.Select(r => r.Id));
            return locked.Count + refused.Count + excess.Count - back.Count;
        }
    }

    private static IOrderedEnumerable<OutingLockRow> Newest(IEnumerable<OutingLockRow> rows)
        => rows.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id);
}
