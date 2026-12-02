namespace RentNearBy.Core.Models.Friends;

internal static class FriendSqlList
{
    public static string List(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

// FriendRequests.Status. The stored word of an open request stays "Pending".
public static class FriendRequestStatuses
{
    public const string Pending = "Pending";
    public const string Accepted = "Accepted";
    public const string Declined = "Declined";
    public const string Cancelled = "Cancelled";
    public const string Expired = "Expired";
    public const string ClosedByBlock = "ClosedByBlock";
    public const string ClosedByDeletion = "ClosedByDeletion";

    public static readonly IReadOnlyList<string> All = [Pending, Accepted, Declined, Cancelled, Expired, ClosedByBlock, ClosedByDeletion];
    public static readonly string SqlList = FriendSqlList.List(All);
}

// FriendRequests.Source. Wire (send body `source`): "search" | "qr" | "profile" | "plan".
public static class FriendRequestSources
{
    public const string Search = "Search";
    public const string Qr = "Qr";
    public const string Profile = "Profile";
    public const string Plan = "Plan";

    public static readonly IReadOnlyList<string> All = [Search, Qr, Profile, Plan];
    public static readonly string SqlList = FriendSqlList.List(All);

    public static string? FromWire(string? wire) => wire switch
    {
        "search" => Search,
        "qr" => Qr,
        "profile" => Profile,
        "plan" => Plan,
        _ => null,
    };
}

// FriendStateDto.state: the pair as one side sees it. Computed, never stored.
public static class FriendStates
{
    public const string None = "none";
    public const string Requested = "requested";
    public const string Received = "received";
    public const string Friends = "friends";
    public const string Cooldown = "cooldown";
    public const string Self = "self";

    public static readonly IReadOnlyList<string> All = [None, Requested, Received, Friends, Cooldown, Self];
}

// SentFriendRequestDto.state.
public static class FriendSentStates
{
    public const string Waiting = "waiting";
    public const string Ended = "ended";
}

// GET /friends/requests?box=.
public static class FriendRequestBoxes
{
    public const string Received = "received";
    public const string Sent = "sent";
}
