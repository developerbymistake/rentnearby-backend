using System.Net;
using System.Net.Sockets;
using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Outings;

// Redis keys of the outing, friend and inbox routes. Order on every write: the NON-refundable attempt permit first, then
// the route's refundable quota. Reads use ONE fixed-window counter per user per minute. Durable caps (creates per day,
// friend requests per day, waiting caps, invites and reports per day) are counted in SQL, never here.
public static class OutingRateLimits
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    public const int AttemptsPerMinute = 30;
    public const int ReadsPerMinute = 120;
    public const int FeedReadsPerMinute = 60;
    public const int PeopleReadsPerMinute = 30;
    public static readonly TimeSpan ProfileDayTtl = TimeSpan.FromHours(26);
    public const int HotGateMax = 30;
    public static readonly TimeSpan HotGateWindow = TimeSpan.FromSeconds(10);
    public const int LockTimeoutRetryAfterSeconds = 2;

    // Taken first by every write route; never given back.
    public static BuddyRateLimit Attempt(Guid userId) => new($"outing:try:{userId}", AttemptsPerMinute, Minute);

    // Fixed window (INCR + EXPIRE): one counter per user per minute; a route's own limit replaces the generic one.
    public static string ReadWindowKey(Guid userId, DateTime nowUtc) => $"outing:rd:{userId}:{MinuteBucket(nowUtc)}";

    public static string FeedWindowKey(Guid userId, DateTime nowUtc) => $"outing:feed:{userId}:{MinuteBucket(nowUtc)}";

    // ONE counter for GET /trips/people and GET /trips/people/near.
    public static string PeopleWindowKey(Guid userId, DateTime nowUtc) => $"outing:ppl:{userId}:{MinuteBucket(nowUtc)}";

    // Traveller profile opens of one user on one IST day (OutingLimits.ProfileOpensPerDay); the key lives ProfileDayTtl.
    public static string ProfileDayKey(Guid userId, DateOnly istDay) => $"profile:day:{userId}:{istDay:yyyyMMdd}";

    // Chat list sync and the afterSeq catch-up read have their own counters, so list refreshes cannot starve a gap fill.
    public const int ChatSyncPerMinute = 30;
    public const int ChatCatchupPerMinute = 240;
    public static string ChatSyncWindowKey(Guid userId, DateTime nowUtc) => $"outing:chatsync:{userId}:{MinuteBucket(nowUtc)}";
    public static string ChatCatchupWindowKey(Guid userId, DateTime nowUtc) => $"outing:chatcatch:{userId}:{MinuteBucket(nowUtc)}";

    public static long MinuteBucket(DateTime nowUtc) => OutingPushKeys.Bucket(nowUtc, 60);

    // Refundable route quotas.
    public static BuddyRateLimit Write(Guid userId) => new($"outing:write:{userId}", 60, Minute);
    public static BuddyRateLimit Create(Guid userId) => new($"outing:create:{userId}", 10, Hour);
    public static BuddyRateLimit JoinSend(Guid userId) => new($"outing:joinreq:{userId}", 20, Hour);
    public static BuddyRateLimit Invite(Guid userId) => new($"outing:invite:{userId}", OutingLimits.InvitesPerDay, Day);
    public static BuddyRateLimit LinkRedeem(Guid userId) => new($"outing:link:{userId}", 20, Hour);
    public static BuddyRateLimit LinkRotate(Guid userId) => new($"outing:rotate:{userId}", 5, Day);
    public static BuddyRateLimit Travel(Guid userId) => new($"outing:travel:{userId}", 30, Hour);
    public static BuddyRateLimit EventCity(Guid userId) => new($"outing:eventcity:{userId}", 30, Day);
    public static BuddyRateLimit Feedback(Guid userId) => new($"outing:feedback:{userId}", OutingLimits.FeedbackPerDay, Day);
    // Read marks: one busy room cannot spend the budget of the others (room first, then the whole user).
    public const int DmReadsPerRoomPerMinute = 30;
    public const int DmReadsPerUserPerMinute = 240;
    public static BuddyRateLimit DmReadRoom(Guid userId, Guid roomId) => new($"outing:dmread:r:{roomId}:{userId}", DmReadsPerRoomPerMinute, Minute);
    public static BuddyRateLimit DmReadUser(Guid userId) => new($"outing:dmread:{userId}", DmReadsPerUserPerMinute, Minute);
    // Replays of an already sent clientMessageId cost no send permit but are bounded here.
    public static BuddyRateLimit ChatReplay(Guid userId) => new($"outing:chatreplay:{userId}", 60, Minute);
    public static BuddyRateLimit WatchOuting(Guid userId) => new($"outing:watch:{userId}", 60, Minute);
    public static BuddyRateLimit TripRoomSend(Guid userId, Guid roomId) => new($"outing:roomsend:{roomId}:{userId}", 12, Minute);
    public static BuddyRateLimit TripRoomFlood(Guid roomId) => new($"outing:roomflood:{roomId}", 120, Minute);

    // Hot outing: after the unlocked pre-check and before the join / redeem transaction; over the gate = 429.
    public static BuddyRateLimit JoinGate(Guid tripId) => new($"outing:join:{tripId}", HotGateMax, HotGateWindow);
    public static BuddyRateLimit RedeemGate(Guid tripId) => new($"outing:redeem:{tripId}", HotGateMax, HotGateWindow);

    // Live hint coalescing: SET NX PX 5000 per (trip, scope); fails open.
    public const int HintGateMilliseconds = 5000;
    public static string HintGateKey(Guid? tripId, string scope) => $"outing:hint:{(tripId is { } id ? id.ToString() : "user")}:{scope}";

    // Per-IP keys exist ONLY for an account younger than 24 h and for unauthenticated routes (carrier NAT).
    public static bool UsesIpKey(DateTime accountCreatedAtUtc, DateTime nowUtc)
        => nowUtc - accountCreatedAtUtc < OutingLimits.NewAccountFor;

    public static BuddyRateLimit CreateIp(string ip) => new($"outing:create:ip:{IpKey(ip)}", 30, Hour);
    public static BuddyRateLimit JoinSendIp(string ip) => new($"outing:joinreq:ip:{IpKey(ip)}", 60, Hour);
    public static BuddyRateLimit FriendRequestIp(string ip) => new($"friend:request:ip:{IpKey(ip)}", 40, Day);
    public static BuddyRateLimit LinkRedeemIp(string ip) => new($"outing:link:ip:{IpKey(ip)}", 60, Hour);
    public static BuddyRateLimit LinkPageIp(string ip) => new($"outing:go:ip:{IpKey(ip)}", 120, Minute);

    // IPv4 as is; IPv6 by its /64 network, so one device cannot rotate through its interface ids.
    public static string IpKey(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        for (var i = 8; i < bytes.Length; i++) bytes[i] = 0;
        return new IPAddress(bytes) + "/64";
    }
}
