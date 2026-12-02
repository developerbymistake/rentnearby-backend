namespace RentNearBy.Core.Models.Buddy;

public sealed record BuddyRateLimit(string Key, int Max, TimeSpan Window);

// Contract 2.0: sliding window keys and limits.
public static class BuddyRateLimitKeys
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    public static BuddyRateLimit TripInvite(Guid userId) => new($"trip:invite:{userId}", BuddyLimits.InvitesPerDay, Day);
    public static BuddyRateLimit TripJoin(Guid userId) => new($"trip:join:{userId}", 20, Hour);
    public static BuddyRateLimit TripMembers(Guid userId) => new($"trip:members:{userId}", 60, Hour);
    public static BuddyRateLimit TripView(Guid userId) => new($"trip:view:{userId}", 120, Minute);
    public static BuddyRateLimit ExpenseRead(Guid userId) => new($"exp:read:{userId}", 60, Minute);
    public static BuddyRateLimit ExpenseWrite(Guid userId) => new($"exp:write:{userId}", 30, Minute);
    public static BuddyRateLimit ExpensePay(Guid userId) => new($"exp:pay:{userId}", 10, Minute);
    public static BuddyRateLimit NoticeRead(Guid userId) => new($"notice:read:{userId}", 120, Minute);
    public static BuddyRateLimit NoticeClear(Guid userId) => new($"notice:clear:{userId}", 10, Minute);
}
