using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Buddy;

// Trip sharing, expense and notice numbers. The relationship numbers moved to FriendLimits.
public static class BuddyLimits
{
    // Party cap of taxi and stay only; plan membership is capped by Trips.Seats.
    public const int MaxTravellers = 12;
    public const int MaxViewers = OutingLimits.SeatsMax;
    public const int InvitesPerDay = OutingLimits.InvitesPerDay;
    public static readonly TimeSpan InviteExpiry = TimeSpan.FromDays(14);
    public static readonly TimeSpan ReinviteAfterDecline = TimeSpan.FromDays(7);

    public const int MinAmount = 1;
    public const int MaxAmount = 500_000;
    public const int MaxLiveExpenses = 500;
    public const int MinSharers = 1;
    public const int MaxSharers = 51;
    public const int TitleMax = 60;
    public const int NoteMax = 200;
    public const int MaxWaitingRequests = 3;
    public const int RejectReasonMax = 120;
    public const int ReportNoteMax = 200;
    public const int ShareWithMaxItems = 50;
    public const int FrozenAfterTripEndDays = 30;
    public const int MinPaymentAmount = 1;
    public const int MaxPaymentAmount = 5_000_000;
    public const int RemindersPerPayerPerDay = 1;
    public static readonly IReadOnlyList<int> AutoReminderDaysAfterEnd = [3, 7];

    public const int NoticeRetentionDays = 30;
    public const int EndedRequestRetentionDays = 90;
    public const int EndedInviteRetentionDays = 90;
    public const int EndedPaymentRetentionDays = 90;

    public const int ExpensePushBucketMinutes = 10;
    public static readonly TimeSpan ExpensePushDelay = TimeSpan.FromSeconds(60);
    public const int PlanPushBucketMinutes = 30;
    public static readonly TimeSpan PlanPushDelay = TimeSpan.FromMinutes(10);

    public const int RequestsPageMax = 50;
    public const int BuddiesPageMax = 100;
    public const int BuddiesPageDefault = 50;
    public const int BlocksPageMax = 50;
    public const int SharedTripsPageMax = 20;
    public const int ExpensesPageMax = 200;
    public const int ExpensesPageDefault = 100;
    public const int NoticesPageMax = 50;
    public const int NoticesPageDefault = 30;
    public const int HistoryMax = 20;
    public const int InviteOptionsMax = 50;
    public const int LedgerPaymentsMax = 300;
    public const int JobBatchSize = 1000;
    public const int ReminderJobTripBatch = 200;
    public const int FindQueryMax = 40;
    public const int SeenIdsMax = 50;
    public const int InviteIdsMax = OutingLimits.SeatsMax;
}
