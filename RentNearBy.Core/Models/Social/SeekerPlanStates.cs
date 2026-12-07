namespace RentNearBy.Core.Models.Social;

// The lock choice and the write allow-list moved to Models/Outings (OutingLockChoice, OutingLockRules).
// The one calm notice at the end of Plus.
public static class SeekerPlanCopy
{
    public const string EndedTitle = "Plus ended";
    public const string NothingLocked = "Bakhli Plus has ended. You are on the free plan now.";

    public static string Ended(int lockedPlans, int lockedEvents, int lockedRides = 0)
    {
        var plans = Math.Max(0, lockedPlans);
        var events = Math.Max(0, lockedEvents);
        var rides = Math.Max(0, lockedRides);
        var total = plans + events + rides;
        if (total == 0) return NothingLocked;
        var parts = new List<string>(3);
        if (plans > 0) parts.Add(plans == 1 ? "1 plan" : $"{plans} plans");
        if (events > 0) parts.Add(events == 1 ? "1 event" : $"{events} events");
        if (rides > 0) parts.Add(rides == 1 ? "1 ride" : $"{rides} rides");
        var list = parts.Count switch
        {
            1 => parts[0],
            2 => $"{parts[0]} and {parts[1]}",
            _ => $"{parts[0]}, {parts[1]} and {parts[2]}",
        };
        var what = $"{list} {(total == 1 ? "is" : "are")}";
        var them = total == 1 ? "it" : "them";
        return $"Plus ended. {what} locked. Subscribe again to unlock {them}, or delete some.";
    }

    public const string HoldNothingLocked = " Nothing is locked yet.";

    public static string WillLock(int count) => count <= 0 ? string.Empty : $" {count} will be locked.";
}
