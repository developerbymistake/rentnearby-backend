using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Friends;

// Sliding-window keys of the friend and person-safety routes. The daily send key is an abuse brake only, sized clearly above
// the plan value: the plan cap (FriendDailyLimit) is answered ONLY by the durable SQL count of FriendRequests.CreatedAt under
// the sender lock (Redis down or flushed never lifts it, and Redis never refuses a request the plan still allows).
public static class FriendRateLimitKeys
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    public static BuddyRateLimit Find(Guid userId) => new($"friend:find:{userId}", FriendLimits.FindPerHour, Hour);
    public static BuddyRateLimit FindIp(string ip) => new($"friend:find:ip:{ip}", FriendLimits.FindPerHourPerIp, Hour);
    public static BuddyRateLimit Request(Guid userId, int perDay) => new($"friend:request:{userId}", RequestDoor(perDay), FriendLimits.DailyWindow);

    public static int RequestDoor(int perDay) => Math.Max(FriendLimits.RequestDoorPerDay, Math.Max(1, perDay) * FriendLimits.RequestDoorPerPlanValue);
    public static BuddyRateLimit Block(Guid userId) => new($"friend:block:{userId}", FriendLimits.BlocksPerHour, Hour);
    public static BuddyRateLimit Report(Guid userId) => new($"report:submit:{userId}", FriendLimits.ReportsPerHour, Hour);
    public static BuddyRateLimit Read(Guid userId) => new($"friend:read:{userId}", 120, Minute);
    public static BuddyRateLimit Write(Guid userId) => new($"friend:write:{userId}", 60, Minute);
    public static BuddyRateLimit ProfileRead(Guid userId) => new($"profile:read:{userId}", 120, Minute);
}
