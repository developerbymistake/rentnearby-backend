namespace RentNearBy.Core.Models.Buddy;

internal static class BuddySql
{
    public static string List(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

public static class TripMemberStatuses
{
    public const string Invited = "Invited";
    public const string Joined = "Joined";
    public const string Declined = "Declined";
    public const string Cancelled = "Cancelled";
    public const string Expired = "Expired";
    public const string Left = "Left";
    // Removed = banned: no request, invite or link brings the person back until the owner unbans.
    public const string Removed = "Removed";
    // The owner lifted the ban: the person may ask or be invited again.
    public const string Unbanned = "Unbanned";

    public static readonly IReadOnlyList<string> All = [Invited, Joined, Declined, Cancelled, Expired, Left, Removed, Unbanned];
    public static readonly IReadOnlyList<string> Former = [Left, Removed];
    public static readonly IReadOnlyList<string> InviteEnded = [Declined, Cancelled, Expired];
    public static readonly string SqlList = BuddySql.List(All);
    public static readonly string InviteEndedSqlList = BuddySql.List(InviteEnded);
}

public static class ExpenseCategories
{
    public const string Stay = "Stay";
    public const string Taxi = "Taxi";
    public const string Food = "Food";
    public const string Fuel = "Fuel";
    public const string Tickets = "Tickets";
    public const string Other = "Other";

    public static readonly IReadOnlyList<string> All = [Stay, Taxi, Food, Fuel, Tickets, Other];
    public static readonly string SqlList = BuddySql.List(All);
}

public static class SplitModes
{
    public const string AllTravellers = "All";
    public const string Chosen = "Chosen";
    public const string Custom = "Custom";

    public static readonly IReadOnlyList<string> All = [AllTravellers, Chosen, Custom];
    public static readonly string SqlList = BuddySql.List(All);
}

public static class ExpenseLinkKinds
{
    public const string Stay = "Stay";
    public const string Taxi = "Taxi";

    public static readonly IReadOnlyList<string> All = [Stay, Taxi];
    public static readonly string SqlList = BuddySql.List(All);
}

public static class RevisionKinds
{
    public const string Added = "Added";
    public const string Edited = "Edited";
    public const string SharedWith = "SharedWith";
    public const string Deleted = "Deleted";

    public static readonly IReadOnlyList<string> All = [Added, Edited, SharedWith, Deleted];
    public static readonly string SqlList = BuddySql.List(All);
}

// Stored and wire spelling; the engine enum LedgerPaymentState.SaysPaid is mapped at the edge (TripLedger).
public static class PaymentStates
{
    public const string Open = "Open";
    public const string SaidPaid = "SaidPaid";
    public const string Received = "Received";
    public const string Withdrawn = "Withdrawn";
    public const string NotReceived = "NotReceived";

    public static readonly IReadOnlyList<string> All = [SaidPaid, Received, Withdrawn, NotReceived];
    public static readonly IReadOnlyList<string> Counting = [SaidPaid, Received];
    public static readonly IReadOnlyList<string> Ended = [Withdrawn, NotReceived];
    public static readonly string SqlList = BuddySql.List(All);
    public static readonly string CountingSqlList = BuddySql.List(Counting);
    public static readonly string EndedSqlList = BuddySql.List(Ended);

    public static LedgerPaymentState ToEngine(string state) => state switch
    {
        SaidPaid => LedgerPaymentState.SaysPaid,
        Received => LedgerPaymentState.Received,
        Withdrawn => LedgerPaymentState.Withdrawn,
        NotReceived => LedgerPaymentState.NotReceived,
        Open => LedgerPaymentState.Open,
        _ => throw new ArgumentException($"Unknown payment state {state}", nameof(state)),
    };

    public static string FromEngine(LedgerPaymentState state) => state switch
    {
        LedgerPaymentState.SaysPaid => SaidPaid,
        LedgerPaymentState.Received => Received,
        LedgerPaymentState.Withdrawn => Withdrawn,
        LedgerPaymentState.NotReceived => NotReceived,
        _ => Open,
    };
}

public static class ExpenseRequestStatuses
{
    public const string Waiting = "Waiting";
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";
    public const string Withdrawn = "Withdrawn";

    public static readonly IReadOnlyList<string> All = [Waiting, Accepted, Rejected, Withdrawn];
    public static readonly string SqlList = BuddySql.List(All);
}

// Kinds stored in UserNotices. Rows hold ids only (actor, trip, ref): never a title, name or text.
public static class NoticeKinds
{
    public const string FriendRequest = "FriendRequest";
    public const string FriendAccepted = "FriendAccepted";
    public const string PlanInvite = "PlanInvite";
    public const string PlanJoined = "PlanJoined";
    public const string MemberRemoved = "MemberRemoved";
    public const string PlanUpdated = "PlanUpdated";
    public const string PlanDeleted = "PlanDeleted";
    public const string PlanHidden = "PlanHidden";
    public const string LinkJoined = "LinkJoined";
    public const string FriendJoined = "FriendJoined";
    public const string PaymentSaidPaid = "PaymentSaidPaid";
    public const string SettleReminder = "SettleReminder";
    public const string PaymentNotReceived = "PaymentNotReceived";
    public const string ExpensesChanged = "ExpensesChanged";
    public const string ExpenseAdded = "ExpenseAdded";
    public const string ShareChanged = "ShareChanged";
    // To the owner, one row per trip: Amount = requests waiting, ActorUserId = the requester (null when more than one).
    public const string ExpenseRequests = "ExpenseRequests";
    // TripId is the entity slot: NoTrip, or the festival id for FestivalReminder.
    public const string StayEditApproved = "StayEditApproved";
    public const string StayEditRejected = "StayEditRejected";
    public const string FestivalReminder = "FestivalReminder";
    // Owner roles: listings hidden by the plan. Seeker: plans and events locked by the plan (Count = locked items).
    public const string PlanLimitsChanged = "PlanLimitsChanged";
    public const string PlansStarting = "PlansStarting";
    // TripId is the entity slot: the request id for JoinRequest (RefId = the trip), the trip for the others.
    public const string JoinRequest = "JoinRequest";
    public const string JoinAccepted = "JoinAccepted";
    public const string JoinDeclined = "JoinDeclined";
    // One row per (traveller, nearby outing) written by the 07:00 IST digest; ActorUserId = the owner.
    public const string NearbyPosted = "NearbyPosted";
    // Count nudges (Amount = how many; the slot is NoTrip) and a waiting request closed because the seats filled.
    public const string ProfileViewsDaily = "ProfileViewsDaily";
    public const string FriendReqWaiting = "FriendReqWaiting";
    public const string JoinSeatsFull = "JoinSeatsFull";
    // A friend created a trip or an event; at most one per creator per IST day; ActorUserId = the creator.
    public const string FriendPosted = "FriendPosted";

    public static readonly IReadOnlyList<string> Friend = [FriendRequest, FriendAccepted, FriendReqWaiting];

    public static readonly IReadOnlyList<string> Social = [JoinRequest, JoinAccepted, JoinDeclined, NearbyPosted, PlanHidden, LinkJoined, FriendJoined, JoinSeatsFull, ProfileViewsDaily, FriendPosted];

    public static readonly IReadOnlyList<string> Owner = [StayEditApproved, StayEditRejected, FestivalReminder, PlanLimitsChanged, PlansStarting];

    // GET /notices?tab=requests | plans.
    public static readonly IReadOnlyList<string> Requests = [FriendRequest, JoinRequest, PlanInvite, FriendReqWaiting];
    public static readonly IReadOnlyList<string> Plans =
        [JoinAccepted, JoinDeclined, PlanJoined, MemberRemoved, PlanUpdated, PlanDeleted, PlanHidden, LinkJoined, FriendJoined, NearbyPosted, JoinSeatsFull, FriendPosted];

    // Kinds about one outing: the reader joins Trips with the caller's visibility predicate (tripTitle null when not visible).
    public static readonly IReadOnlyList<string> Outing =
        [PlanInvite, PlanJoined, MemberRemoved, PlanUpdated, PlanDeleted, PlanHidden, LinkJoined, FriendJoined, JoinRequest, JoinAccepted, JoinDeclined, NearbyPosted,
         JoinSeatsFull, FriendPosted];

    public static readonly IReadOnlyList<string> All =
    [
        FriendRequest, FriendAccepted, PlanInvite, PlanJoined, MemberRemoved, PlanUpdated, PlanDeleted, PlanHidden, LinkJoined, FriendJoined,
        PaymentSaidPaid, SettleReminder, PaymentNotReceived, ExpensesChanged, ExpenseAdded, ShareChanged,
        StayEditApproved, StayEditRejected, FestivalReminder, PlanLimitsChanged, PlansStarting,
        JoinRequest, JoinAccepted, JoinDeclined, NearbyPosted, ProfileViewsDaily, FriendReqWaiting, JoinSeatsFull,
        FriendPosted, ExpenseRequests,
    ];
    public static readonly IReadOnlyList<string> WithAmount = [PaymentSaidPaid, SettleReminder, PaymentNotReceived, ExpenseAdded, ShareChanged];
    // Rows that go with the outing kinds when a person stops being a member (removed, blocked, left): OutingNotices.GoneKinds.
    public static readonly IReadOnlyList<string> GoneOnRemove = [PlanUpdated, ExpenseAdded, ShareChanged];
    public static readonly string SqlList = BuddySql.List(All);

    public static readonly Guid NoTrip = Guid.Empty;
}

public static class ReportScopes
{
    public const string Listing = "Listing";
    public const string User = "User";

    public static readonly IReadOnlyList<string> All = [Listing, User];
    public static readonly string SqlList = BuddySql.List(All);
}

public static class UserReportContexts
{
    public const string Request = "Request";
    public const string Friend = "Friend";
    public const string Find = "Find";
    public const string Trip = "Trip";
    public const string Profile = "Profile";
    public const string Plan = "Plan";
    public const string Event = "Event";
    public const string Chat = "Chat";
    public const string JoinReq = "JoinReq";
    public const string Ride = "Ride";

    public static readonly IReadOnlyList<string> All = [Request, Friend, Find, Trip, Profile, Plan, Event, Chat, JoinReq, Ride];
}

public static class TripAccessStatuses
{
    public const string Owner = "Owner";
    public const string Joined = TripMemberStatuses.Joined;
    public const string Left = TripMemberStatuses.Left;
    public const string Removed = TripMemberStatuses.Removed;
    public const string Deleted = "Deleted";
}
