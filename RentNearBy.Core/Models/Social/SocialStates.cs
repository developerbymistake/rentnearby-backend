namespace RentNearBy.Core.Models.Social;

internal static class SocialSqlList
{
    public static string List(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

public static class SocialGenders
{
    public const string Male = "Male";
    public const string Female = "Female";
    public const string Other = "Other";

    public static readonly IReadOnlyList<string> All = [Male, Female, Other];
    public static readonly string SqlList = SocialSqlList.List(All);
}

// Trips.JoinGender: A anyone, M men only, F women only.
public static class JoinGenders
{
    public const string Anyone = "A";
    public const string Men = "M";
    public const string Women = "F";

    public static readonly IReadOnlyList<string> All = [Anyone, Men, Women];
    public static readonly string SqlList = SocialSqlList.List(All);

    // Feed filter `who` (spec 22): any (default, every post) | anyone | women | men.
    public const string WhoAny = "any";
    public const string WhoAnyone = "anyone";
    public const string WhoWomen = "women";
    public const string WhoMen = "men";

    // true = a known value; code = the join rule to match, null = every post.
    public static bool TryWhoFilter(string? who, out string? code)
    {
        code = who switch
        {
            WhoAnyone => Anyone,
            WhoWomen => Women,
            WhoMen => Men,
            _ => null,
        };
        return who is null or WhoAny || code is not null;
    }
}

// UserProfiles.MessagePolicy: who may start a direct chat.
public static class MessagePolicies
{
    public const string Everyone = "Everyone";
    public const string Friends = "Friends";

    public static readonly IReadOnlyList<string> All = [Everyone, Friends];
    public static readonly string SqlList = SocialSqlList.List(All);
}

public static class JoinRequestStatuses
{
    public const string Waiting = "Waiting";
    public const string Accepted = "Accepted";
    public const string Declined = "Declined";
    public const string Cancelled = "Cancelled";
    public const string Expired = "Expired";
    public const string ClosedByBlock = "ClosedByBlock";
    // The outing was locked, hidden, completed or deleted while the request waited.
    public const string Closed = "Closed";

    public static readonly IReadOnlyList<string> All = [Waiting, Accepted, Declined, Cancelled, Expired, ClosedByBlock, Closed];
    public static readonly string SqlList = SocialSqlList.List(All);
}

// PublicTrip.myJoin.
public static class MyJoinStates
{
    public const string None = "none";
    public const string Requested = "requested";
    public const string Member = "member";
    public const string Declined = "declined";
    // Owner 2026-11-27: the host removed this member; a new request is refused (CannotRejoin).
    public const string Removed = "removed";
}

public static class TripJoinedVia
{
    public const string Invite = "Invite";
    public const string Request = "Request";
    public const string Link = "Link";

    public static readonly IReadOnlyList<string> All = [Invite, Request, Link];
    public static readonly string SqlList = SocialSqlList.List(All);
}

public static class ChatKinds
{
    public const string Direct = "D";
    public const string Trip = "T";

    public static readonly IReadOnlyList<string> All = [Direct, Trip];
    public static readonly string SqlList = SocialSqlList.List(All);
}

public static class ChatRoomStatuses
{
    public const string Request = "Request";
    public const string Active = "Active";
    public const string Declined = "Declined";

    public static readonly IReadOnlyList<string> All = [Request, Active, Declined];
    public static readonly string SqlList = SocialSqlList.List(All);
}

// ChatRoomMembers.ListBucket.
public static class ChatBuckets
{
    public const string People = "P";
    public const string Trips = "T";
    public const string Requests = "R";
    public const string Hidden = "X";

    public static readonly IReadOnlyList<string> All = [People, Trips, Requests, Hidden];
    public static readonly string SqlList = SocialSqlList.List(All);

    // Query value of GET /social/chat/rooms?bucket=.
    public static string? FromQuery(string? bucket) => bucket switch
    {
        "people" => People,
        "trips" => Trips,
        "requests" => Requests,
        _ => null,
    };
}

public static class ChatLocks
{
    public const string None = "none";
    public const string AwaitingReply = "awaitingReply";
    public const string Limit = "limit";
    public const string Left = "left";
    // Owner 2026-11-27: a trip group room for a member without the SeekerGroupChat switch (read only, Plus prompt).
    public const string Plus = "plus";
    // I-39: the trip owner set "Only me"; a member reads only.
    public const string OwnerOnly = "ownerOnly";
}

public static class ChatSystemKinds
{
    public const string Joined = "joined";
    public const string Left = "left";
    public const string SendMode = "sendmode";

    public static readonly IReadOnlyList<string> All = [Joined, Left, SendMode];
    public static readonly string SqlList = SocialSqlList.List(All);
}

// ListingReports.ListingType values of the social feature (User already exists in ReportScopes).
public static class SocialReportTypes
{
    public const string Plan = "Plan";
    public const string Event = "Event";
    public const string Message = "Message";
    public const string Ride = "Ride";

    public static readonly IReadOnlyList<string> All = [Plan, Event, Message, Ride];
    public static readonly IReadOnlyList<string> Outings = [Plan, Event, Ride];
    public static readonly string OutingSqlList = SocialSqlList.List(Outings);

    public static string OfKind(string outingKind) => outingKind switch
    {
        RentNearBy.Core.Models.Outings.OutingKinds.Event => Event,
        RentNearBy.Core.Models.Outings.OutingKinds.Ride => Ride,
        _ => Plan,
    };

    public static bool IsOuting(string? type) => type is Plan or Event or Ride;
}

// Seeded ReportReasons rows the server acts on.
public static class SocialReportReasons
{
    // Filed by the outing owner, or by 2 Joined members of a gender-limited outing: sets UserProfiles.GenderReviewAt.
    public static readonly Guid WrongGenderId = new("c2000000-0000-0000-0000-000000000011");
    public const string WrongGenderName = "Wrong gender";
}

// Scopes of the hub event SocialChanged. Outing and friend changes use PlanChanged (OutingLive), not this event.
public static class SocialLiveScopes
{
    public const string JoinRequests = "joinRequests";
    public const string MyJoinRequests = "myJoinRequests";
    public const string Posts = "posts";
    public const string Limits = "limits";
    public const string Profile = "profile";
    public const string TripInvites = "tripInvites";
}

// SignalR events of the social chat (always to dm_{userId} groups).
public static class DmResyncReasons
{
    public const string Overflow = "overflow";
    public const string Restart = "restart";
    public const string Manual = "manual";
}

public static class ChatLockReasons
{
    public const string None = "none";
    public const string Left = "left";
    public const string Removed = "removed";
    public const string Closed = "closed";
}

public static class SocialHubEventNames
{
    public const string DmMessage = "DmMessage";
    public const string DmRead = "DmRead";
    public const string DmRoomChanged = "DmRoomChanged";
    public const string DmUnread = "DmUnread";
    // Hint {roomId, onlyOwnerSends, ownerName}: the trip owner changed who can send; the app re-reads its room.
    public const string DmRoomSettings = "DmRoomSettings";
    public const string SessionEnded = "SessionEnded";
    // Hint {roomId, seq, unread}: the caller read a room on another device; this device clears its badge.
    public const string DmSelfRead = "DmSelfRead";
    // Hint {reason, retryAfterMs?}: the client must sync its rooms (see DmResyncReasons).
    public const string DmResync = "DmResync";
    // Hint {roomId, tripId}: the room's lock, membership or trip window changed; the app re-reads that room.
    public const string DmRoomRefresh = "DmRoomRefresh";

    public static string Group(Guid userId) => $"dm_{userId}";
}
