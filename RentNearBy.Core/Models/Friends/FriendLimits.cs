namespace RentNearBy.Core.Models.Friends;

// Relationship numbers (moved from BuddyLimits). Requests per day is NOT here: it is the plan key
// SeekerPlanKeys.FriendRequestsPerDay (Free 2 / Plus 10), counted in SQL over a rolling 24 h.
public static class FriendLimits
{
    public const int FindPerHour = 20;
    public const int FindPerHourPerIp = 60;
    public const int MaxWaitingSent = 20;
    public const int MaxPendingReceived = 100;
    public const int MaxFriends = 500;
    public const int RequestPushesPerHour = 5;
    public static readonly TimeSpan RequestExpiry = TimeSpan.FromDays(14);
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromDays(30);
    public static readonly TimeSpan EndedSentShownFor = TimeSpan.FromDays(7);
    public static readonly TimeSpan DailyWindow = TimeSpan.FromHours(24);

    // Redis front door of POST /friends/requests: an abuse brake only, never the plan number. It also counts what uses no
    // plan slot (crossing accept, replay, unknown target), so it stays clearly above the highest plan value.
    public const int RequestDoorPerDay = 60;
    public const int RequestDoorPerPlanValue = 4;

    public const int MaxBlocks = 1000;
    public const int BlocksPerHour = 30;
    public const int ReportsPerHour = 5;

    // Automatic hold: PROVISIONAL, blocks only new outbound contact; only an admin extends it.
    public const int AutoHoldReports = 3;
    public const int AutoHoldReporters = 3;
    public const int AutoHoldProvisionalHours = 72;
    public const int AutoHoldReporterMinAgeDays = 7;
    public static readonly TimeSpan AutoHoldWindow = TimeSpan.FromDays(30);
    public static readonly TimeSpan AutoHoldFor = TimeSpan.FromHours(AutoHoldProvisionalHours);
    public static readonly TimeSpan MaxAdminHold = TimeSpan.FromDays(365);
}
