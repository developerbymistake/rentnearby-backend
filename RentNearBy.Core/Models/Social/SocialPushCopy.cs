using System.Text.Json;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Social;

// Contract 3.6 / 5: the direct chat and nearby digest pushes (outing pushes: OutingPushCopy). Lock-screen rule: a push names at
// most the actor's first name; never message text, a note, a title, a city or a date. Text lives only in the transient outbox row.
public static class SocialPushCopy
{
    public const string ChatTitle = "New message";

    // Contract 3.6: a chat push older than this is never delivered.
    public static readonly TimeSpan ChatPushLife = TimeSpan.FromHours(1);

    private static string N(Guid id) => id.ToString("N");

    private static string Args(params (string Key, string Value)[] pairs) => JsonSerializer.Serialize(pairs.ToDictionary(p => p.Key, p => p.Value));

    // One per room per receiver per minute and read floor; the tag collapses the room's pushes on the phone.
    public static PushSpec DirectMessage(Guid toUserId, Guid roomId, string? senderName, long readSeq, DateTime nowUtc) => new(
        toUserId, NotificationTypes.SocialChatMessage, OutingPushKeys.Chat(roomId, toUserId, nowUtc, readSeq),
        ChatTitle, $"{OutingPushCopy.First(senderName)} sent you a message",
        UserNotificationRoutes.DmRoom, Args(("roomId", roomId.ToString())), $"dm:{N(roomId)}", Expires: ChatPushLife);

    // The nearby digest is sent at 07:00 IST; never delivered after the evening.
    public static readonly TimeSpan NearbyPushLife = TimeSpan.FromHours(14);

    // The 07:00 IST digest: one per receiver per IST day. One outing names the owner and opens it; several give the count and
    // open the outing feed.
    public static PushSpec NearbyDigest(Guid toUserId, int trips, Guid firstTripId, string? posterName, DateOnly todayIst) => trips <= 1
        ? new PushSpec(toUserId, NotificationTypes.SocialNearbyTrips, NearbyKey(toUserId, todayIst),
            "Plan near you", $"{OutingPushCopy.First(posterName)} made a plan near you",
            OutingRoutes.Outing, Args(("tripId", firstTripId.ToString())), $"nearby:{N(toUserId)}", Expires: NearbyPushLife)
        : new PushSpec(toUserId, NotificationTypes.SocialNearbyTrips, NearbyKey(toUserId, todayIst),
            "Plans near you", $"{trips} new plans near you",
            UserNotificationRoutes.OutingFeed, Args(), $"nearby:{N(toUserId)}", Expires: NearbyPushLife);

    public static string NearbyKey(Guid toUserId, DateOnly todayIst) => $"nearby:{N(toUserId)}:{todayIst:yyyyMMdd}";
}
