using System.Text.Json;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Social;

// Copy of the daily views push, the Sunday friend request push and the "seats are full" push. Counts only: never a name,
// never an outing title. data = {type, route, args} with ids only.
public static class NudgePushCopy
{
    public const string ViewsTitle = "Your profile is getting noticed";
    public const string FriendsTitle = "Friend requests are waiting";
    public const string SeatsFullTitle = "Seats are full";

    public static string ViewsBody(int count)
        => count == 1 ? "1 traveller viewed your profile yesterday." : $"{count} travellers viewed your profile yesterday.";

    public static string FriendsBody(int count)
        => count == 1 ? "1 person is waiting for your reply." : $"{count} people are waiting for your reply.";

    public static string SeatsFullBody(string kind)
        => $"The {OutingPushCopy.KindWord(kind)} you asked to join has no seats left. Your join request has been closed.";

    public static PushSpec ProfileViews(Guid userId, int count, DateOnly todayIst) => new(
        userId, NotificationTypes.ProfileViewed, OutingPushKeys.ProfileViews(userId, todayIst),
        ViewsTitle, ViewsBody(count), FriendPushCopy.ProfileViewsRoute, "{}", $"pview:{userId:N}");

    public static PushSpec FriendsWaiting(Guid userId, int count, DateOnly todayIst) => new(
        userId, NotificationTypes.FriendRequestsWaiting, OutingPushKeys.FriendsWaiting(userId, todayIst),
        FriendsTitle, FriendsBody(count), OutingRoutes.FriendRequests,
        JsonSerializer.Serialize(new Dictionary<string, string> { ["tab"] = FriendPushCopy.TabReceived }), $"friendwait:{userId:N}");

    public static PushSpec SeatsFull(Guid requesterId, Guid requestId, Guid tripId, string kind) => new(
        requesterId, NotificationTypes.JoinSeatsFull, OutingPushKeys.SeatsFull(requestId),
        SeatsFullTitle, SeatsFullBody(kind), OutingRoutes.Outing,
        JsonSerializer.Serialize(new Dictionary<string, string> { ["tripId"] = tripId.ToString() }), $"seatsfull:{tripId:N}");
}
