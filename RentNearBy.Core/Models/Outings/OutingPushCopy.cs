using System.Text.Json;
using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Outings;

// App routes the outing notices and pushes open (route names of outing_route_names.dart).
public static class OutingRoutes
{
    public const string Outing = "/outing";
    public const string FriendRequests = "/friend-requests";
    public const string Friends = "/friends";
    public const string Traveller = UserNotificationRoutes.Traveller;
    public const string MyOutings = "/my-outings";
    public const string DmRoom = UserNotificationRoutes.DmRoom;
    public const string Notifications = UserNotificationRoutes.Notifications;
}

// Every push of plans, events and rides. Lock-screen rule (ARCH 5.12): a push names at most the actor's FIRST name; never the
// outing title, about, note, city, date or place, never a username. data = {type, route, args} with ids only.
public static class OutingPushCopy
{
    public static readonly TimeSpan ChatPushLife = TimeSpan.FromHours(1);
    public static readonly TimeSpan UpdatedDelay = TimeSpan.FromMinutes(10);

    private static string N(Guid id) => id.ToString("N");

    private static string Args(params (string Key, string Value)[] pairs) => JsonSerializer.Serialize(pairs.ToDictionary(p => p.Key, p => p.Value));

    public static string KindWord(string kind) => kind switch
    {
        OutingKinds.Event => "event",
        OutingKinds.Ride => "ride",
        _ => "plan",
    };

    // First name only; never the username or the full name.
    public static string First(string? name)
    {
        var t = name?.Trim();
        if (string.IsNullOrEmpty(t)) return "Someone";
        var space = t.IndexOf(' ');
        return space < 0 ? t : t[..space];
    }

    private static string Page(Guid tripId) => Args(("tripId", tripId.ToString()));

    private static string Mine(string kind) => Args(("kind", KindWord(kind)));

    public static PushSpec JoinRequest(Guid ownerId, Guid tripId, string kind, string? requesterName, DateTime nowUtc) => new(
        ownerId, NotificationTypes.SocialJoinRequest, OutingPushKeys.Join(tripId, ownerId, nowUtc),
        "Join request", $"{First(requesterName)} asked to join your {KindWord(kind)}.",
        OutingRoutes.Outing, Args(("tripId", tripId.ToString()), ("openRequests", "true")), $"joinreq:{N(tripId)}");

    public static PushSpec JoinRequestsFull(Guid ownerId, Guid tripId, string kind) => new(
        ownerId, NotificationTypes.SocialJoinRequestsFull, $"reqfull:{N(tripId)}",
        "Join requests", $"Your {KindWord(kind)} has {OutingLimits.PendingRequestsMax} requests. Review them.",
        OutingRoutes.Outing, Args(("tripId", tripId.ToString()), ("openRequests", "true")), $"joinreq:{N(tripId)}");

    public static PushSpec JoinAccepted(Guid requesterId, Guid requestId, Guid tripId, string kind, string? ownerName) => new(
        requesterId, NotificationTypes.SocialJoinAccepted, OutingPushKeys.JoinAccepted(requestId),
        "You are in", $"{First(ownerName)} accepted you to the {KindWord(kind)}.",
        OutingRoutes.Outing, Page(tripId), $"joinacc:{N(tripId)}");

    public static PushSpec Invite(Guid inviteeId, Guid memberId, int memberVersion, Guid tripId, string kind, string? ownerName) => new(
        inviteeId, NotificationTypes.TripInvite, OutingPushKeys.Invite(memberId, memberVersion),
        $"{char.ToUpperInvariant(KindWord(kind)[0])}{KindWord(kind)[1..]} invite", $"{First(ownerName)} invited you to a {KindWord(kind)}.",
        OutingRoutes.Outing, Args(("tripId", tripId.ToString()), ("memberId", memberId.ToString())), $"tripinv:{N(tripId)}");

    // An invite accepted.
    public static PushSpec MemberJoined(Guid ownerId, Guid tripId, Guid userId, string kind, string? name) => new(
        ownerId, NotificationTypes.TripMemberJoined, OutingPushKeys.MemberJoined(tripId, userId),
        "New member", $"{First(name)} joined your {KindWord(kind)}.",
        OutingRoutes.Outing, Page(tripId), $"tripjoin:{N(tripId)}");

    // A friend of the owner joined a friends outing directly.
    public static PushSpec FriendJoined(Guid ownerId, Guid tripId, Guid userId, string kind, string? name) => new(
        ownerId, NotificationTypes.FriendJoined, OutingPushKeys.MemberJoined(tripId, userId),
        "New member", $"{First(name)} joined your {KindWord(kind)}.",
        OutingRoutes.Outing, Page(tripId), $"tripjoin:{N(tripId)}");

    // Coalesced per outing per 5 minutes.
    public static PushSpec LinkJoined(Guid ownerId, Guid tripId, string? name, DateTime nowUtc) => new(
        ownerId, NotificationTypes.LinkJoined, OutingPushKeys.LinkJoined(tripId, ownerId, nowUtc),
        "New member", $"{First(name)} joined with your link.",
        OutingRoutes.Outing, Page(tripId), $"tripjoin:{N(tripId)}");

    public static PushSpec Removed(Guid userId, Guid tripId, string kind, DateTime nowUtc) => new(
        userId, NotificationTypes.TripMemberRemoved, OutingPushKeys.Removed(tripId, userId, nowUtc),
        $"Removed from a {KindWord(kind)}", $"You are no longer in this {KindWord(kind)}.",
        OutingRoutes.MyOutings, Mine(kind), $"triprem:{N(tripId)}");

    public static PushSpec Updated(Guid memberId, Guid tripId, string kind, string? ownerName, DateTime nowUtc) => new(
        memberId, NotificationTypes.TripPlanUpdated, OutingPushKeys.Updated(tripId, memberId, nowUtc),
        $"{char.ToUpperInvariant(KindWord(kind)[0])}{KindWord(kind)[1..]} updated", $"{First(ownerName)} changed a {KindWord(kind)} you joined.",
        OutingRoutes.Outing, Page(tripId), $"planupd:{N(tripId)}", Delay: UpdatedDelay);

    public static PushSpec Deleted(Guid memberId, Guid tripId, string kind, string? ownerName) => new(
        memberId, NotificationTypes.TripDeletedForViewer, OutingPushKeys.Deleted(tripId, memberId),
        $"{char.ToUpperInvariant(KindWord(kind)[0])}{KindWord(kind)[1..]} cancelled", $"{First(ownerName)} cancelled a {KindWord(kind)} you joined.",
        OutingRoutes.MyOutings, Mine(kind), $"plandel:{N(tripId)}");

    public static PushSpec Hidden(Guid memberId, Guid tripId) => new(
        memberId, NotificationTypes.PlanHidden, OutingPushKeys.Hidden(tripId, memberId),
        "Plan not available", "A plan you joined is no longer available.",
        OutingRoutes.MyOutings, Args(), $"planhid:{N(tripId)}");

    // Group chat: the title is the plan or event name, the body names the sender's first name. Never the message text. One push per
    // receiver per read floor; the tag collapses the room's pushes on the phone.
    public static PushSpec ChatMessage(Guid toUserId, Guid roomId, string? senderName, string? tripTitle, long readSeq, DateTime nowUtc) => new(
        toUserId, NotificationTypes.SocialTripChatMessage, OutingPushKeys.ChatByRead(roomId, toUserId, readSeq, nowUtc),
        string.IsNullOrWhiteSpace(tripTitle) ? "New message" : tripTitle.Trim(), $"{First(senderName)} sent a message",
        OutingRoutes.DmRoom, Args(("roomId", roomId.ToString())), $"dm:{N(roomId)}", Expires: ChatPushLife);
}
