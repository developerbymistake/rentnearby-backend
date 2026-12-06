namespace RentNearBy.Core.Models.Outings;

// Builders of the unique outbox Key (max 120 characters). A second push inside the same bucket hits ON CONFLICT DO NOTHING,
// so pushes coalesce without Redis; the notice row and the badge still update every time.
public static class OutingPushKeys
{
    public const int ChatBucketSeconds = 60;
    public const int ChatGroupBucketSeconds = 600;
    public const int JoinBucketSeconds = 300;
    public const int UpdatedBucketSeconds = 900;
    public const int FriendRequestBucketSeconds = 3600 / 5;
    public const int MassPushSpreadMinutes = 15;

    // One join-request push per outing per 5 minutes to its owner.
    public static string Join(Guid tripId, Guid ownerId, DateTime nowUtc) => $"joinreq:{tripId:N}:{ownerId:N}:{Bucket(nowUtc, JoinBucketSeconds)}";

    // One "plan updated" push per member per outing per 15 minutes.
    public static string Updated(Guid tripId, Guid memberId, DateTime nowUtc) => $"planupd:{tripId:N}:{memberId:N}:{Bucket(nowUtc, UpdatedBucketSeconds)}";

    // One chat push per room per receiver per 60 seconds, and a fresh key once the receiver's read floor (readSeq) moves.
    public static string Chat(Guid roomId, Guid receiverId, DateTime nowUtc, long readSeq)
        => $"chat:{roomId:N}:{receiverId:N}:{Bucket(nowUtc, ChatBucketSeconds)}:{readSeq}";

    // Group chat: one push per receiver per read floor per 10 minutes. A new push goes out again once the receiver has read something
    // or the bucket turns; inside it the next messages collapse (ON CONFLICT DO NOTHING) and the phone tag dm:<room> keeps one line.
    public static string ChatByRead(Guid roomId, Guid receiverId, long readSeq, DateTime nowUtc)
        => $"chat:{roomId:N}:{receiverId:N}:r{readSeq}:{Bucket(nowUtc, ChatGroupBucketSeconds)}";

    [Obsolete("Pass the receiver read floor so a push after a read is not dropped.")]
    public static string Chat(Guid roomId, Guid receiverId, DateTime nowUtc) => $"chat:{roomId:N}:{receiverId:N}:{Bucket(nowUtc, ChatBucketSeconds)}";

    // At most 5 friend-request pushes per receiver per hour (one per 12 minute bucket).
    public static string FriendRequest(Guid receiverId, DateTime nowUtc) => $"friendreq:{receiverId:N}:{Bucket(nowUtc, FriendRequestBucketSeconds)}";

    // Once-only pushes: one per fact.
    public static string FriendAccepted(Guid requestId) => $"friendacc:{requestId:N}";
    public static string JoinAccepted(Guid requestId) => $"joinacc:{requestId:N}";
    public static string Invite(Guid memberId, int version) => $"planinv:{memberId:N}:{version}";
    public static string MemberJoined(Guid tripId, Guid userId) => $"planjoin:{tripId:N}:{userId:N}";
    public static string LinkJoined(Guid tripId, Guid ownerId, DateTime nowUtc) => $"linkjoin:{tripId:N}:{ownerId:N}:{Bucket(nowUtc, JoinBucketSeconds)}";
    public static string Removed(Guid tripId, Guid userId, DateTime nowUtc) => $"planrem:{tripId:N}:{userId:N}:{Bucket(nowUtc, ChatBucketSeconds)}";
    public static string Deleted(Guid tripId, Guid memberId) => $"plandel:{tripId:N}:{memberId:N}";
    public static string Hidden(Guid tripId, Guid memberId) => $"planhid:{tripId:N}:{memberId:N}";
    // One profile-views push per viewed person per IST day.
    public static string ProfileViews(Guid viewedId, DateOnly istDay) => $"pview:{viewedId:N}:{istDay.DayNumber}";
    public static string FriendsWaiting(Guid userId, DateOnly istDay) => $"friendwait:{userId:N}:{istDay:yyyyMMdd}";
    public static string SeatsFull(Guid requestId) => $"seatsfull:{requestId:N}";

    public static long Bucket(DateTime nowUtc, int seconds)
        => (long)(nowUtc - DateTime.UnixEpoch).TotalSeconds / seconds;

    // Mass pushes (07:00 digest, plan reconcile) are paced with NextAttemptAt: slot i of n inside the spread.
    public static DateTime Paced(DateTime nowUtc, int index, int total)
        => total <= 1 ? nowUtc : nowUtc.AddSeconds((double)MassPushSpreadMinutes * 60 * index / total);
}
