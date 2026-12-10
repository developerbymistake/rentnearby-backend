using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Buddy;

public sealed record NoticeRoute(string Route, IReadOnlyDictionary<string, string> Args);

// Contract 4.1: kind -> app route + args (computed on read, never stored). Owner roles kinds (owner CONTRACT_BACKEND 5.3) route by
// the viewer's listing kind; TripId is their entity slot (the festival id for FestivalReminder). The reader adds festival dates.
// JoinRequest: the slot is the request id and RefId the outing.
public static class NoticeRoutes
{
    public static NoticeRoute For(string kind, Guid tripId, Guid? refId, string? listingKind = null)
    {
        var trip = tripId.ToString();
        return kind switch
        {
            NoticeKinds.FriendRequest => new(OutingRoutes.FriendRequests, Args()),
            NoticeKinds.FriendAccepted => new(OutingRoutes.Friends, Args()),
            NoticeKinds.FriendReqWaiting => new(OutingRoutes.FriendRequests, Args(("tab", FriendPushCopy.TabReceived))),
            NoticeKinds.ProfileViewsDaily => new(FriendPushCopy.ProfileViewsRoute, Args()),
            NoticeKinds.JoinSeatsFull => new(OutingRoutes.Outing, Args(("tripId", trip))),
            NoticeKinds.PlanInvite => new(OutingRoutes.Outing, Args(("tripId", trip), ("memberId", refId?.ToString() ?? string.Empty))),
            NoticeKinds.PlanJoined or NoticeKinds.LinkJoined or NoticeKinds.FriendJoined or NoticeKinds.PlanUpdated
                or NoticeKinds.JoinAccepted or NoticeKinds.NearbyPosted or NoticeKinds.FriendPosted
                => new(OutingRoutes.Outing, Args(("tripId", trip))),
            NoticeKinds.JoinRequest => new(OutingRoutes.Outing, Args(("tripId", refId?.ToString() ?? string.Empty), ("openRequests", "true"))),
            NoticeKinds.JoinDeclined or NoticeKinds.MemberRemoved or NoticeKinds.PlanDeleted or NoticeKinds.PlanHidden
                => new(OutingRoutes.MyOutings, Args()),
            NoticeKinds.ExpenseRequests => new(UserNotificationRoutes.TripExpenseRequests, Args(("tripId", trip))),
            NoticeKinds.PaymentSaidPaid => new(UserNotificationRoutes.TripExpenses, Args(("tripId", trip), ("tab", "balances"))),
            NoticeKinds.SettleReminder or NoticeKinds.PaymentNotReceived or NoticeKinds.ExpensesChanged
                or NoticeKinds.ExpenseAdded or NoticeKinds.ShareChanged
                => new(UserNotificationRoutes.TripExpenses, Args(("tripId", trip))),
            NoticeKinds.StayEditApproved or NoticeKinds.StayEditRejected => new(UserNotificationRoutes.MyStays, Args()),
            NoticeKinds.FestivalReminder => listingKind == ListingKinds.Taxi
                ? new(UserNotificationRoutes.TaxiRoutesAndFares, Args(("section", "routes")))
                : new(UserNotificationRoutes.StaySpecialPrices, Args(("festivalId", trip))),
            // A Seeker's lock notice opens his plans; an owner's opens the hidden listings of his kind.
            NoticeKinds.PlanLimitsChanged => listingKind switch
            {
                ListingKinds.Taxi => new(UserNotificationRoutes.TaxiPlanVisible, Args()),
                ListingKinds.Stay => new(UserNotificationRoutes.StayPlanVisible, Args()),
                _ => new(OutingRoutes.MyOutings, Args(("locked", "true"))),
            },
            NoticeKinds.PlansStarting => new(UserNotificationRoutes.Plans, Args()),
            _ => new(UserNotificationRoutes.Notifications, Args()),
        };
    }

    private static IReadOnlyDictionary<string, string> Args(params (string Key, string Value)[] pairs)
    {
        var d = new Dictionary<string, string>();
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }
}
