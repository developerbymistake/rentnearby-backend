using System.Text.Json;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models.Friends;

// Pushes of the friend routes. A push names at most the actor's FIRST name: never a username, title, city or note.
// data = {type, route, args} with ids only.
public static class FriendPushCopy
{
    public const string Route = "/friends";
    public const string TabReceived = "received";
    public const string TabFriends = "friends";
    public const string ProfileViewsRoute = "/profile-views";

    private static string Args(string tab) => JsonSerializer.Serialize(new Dictionary<string, string> { ["tab"] = tab });

    // Key = one 12 minute bucket per receiver: at most 5 request pushes an hour; the notice and the badge still update.
    public static PushSpec RequestReceived(Guid toUserId, string fromName, DateTime nowUtc) => new(
        toUserId, NotificationTypes.FriendRequestReceived, OutingPushKeys.FriendRequest(toUserId, nowUtc),
        "Friend request", $"{SocialRules.FirstName(fromName)} wants to be your friend.",
        Route, Args(TabReceived), $"friendreq:{toUserId:N}");

    public static PushSpec RequestAccepted(Guid senderUserId, Guid requestId, string accepterName) => new(
        senderUserId, NotificationTypes.FriendRequestAccepted, OutingPushKeys.FriendAccepted(requestId),
        "Request accepted", $"{SocialRules.FirstName(accepterName)} is now your friend.",
        Route, Args(TabFriends), $"friendacc:{senderUserId:N}");

    // A Plus user with NotifyProfileViews on: at most ONE a day, no name on the lock screen.
    public static PushSpec ProfileViewed(Guid viewedUserId, DateOnly istDay) => new(
        viewedUserId, NotificationTypes.ProfileViewed, OutingPushKeys.ProfileViews(viewedUserId, istDay),
        "Profile views", "Someone viewed your profile.",
        ProfileViewsRoute, "{}", $"pview:{viewedUserId:N}");
}
