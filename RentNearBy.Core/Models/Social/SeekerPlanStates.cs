namespace RentNearBy.Core.Models.Social;

// The lock choice and the write allow-list moved to Models/Outings (OutingLockChoice, OutingLockRules).
// The one calm notice at the end of Plus.
public static class SeekerPlanCopy
{
    public const string EndedTitle = "Plus ended";
    public const string NothingLocked = "Bakhli Plus has ended. You are on the free plan now.";

    public static string Ended(int lockedPlans, int lockedEvents)
    {
        var plans = Math.Max(0, lockedPlans);
        var events = Math.Max(0, lockedEvents);
        if (plans + events == 0) return NothingLocked;
        var what = (plans, events) switch
        {
            (_, 0) => plans == 1 ? "1 plan is" : $"{plans} plans are",
            (0, _) => events == 1 ? "1 event is" : $"{events} events are",
            _ => $"{(plans == 1 ? "1 plan" : $"{plans} plans")} and {(events == 1 ? "1 event" : $"{events} events")} are",
        };
        var them = plans + events == 1 ? "it" : "them";
        return $"Plus ended. {what} locked. Subscribe again to unlock {them}, or delete some.";
    }

    public const string HoldNothingLocked = " Nothing is locked yet.";

    public static string WillLock(int count) => count <= 0 ? string.Empty : $" {count} will be locked.";
}
