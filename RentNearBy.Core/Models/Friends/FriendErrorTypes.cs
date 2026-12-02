namespace RentNearBy.Core.Models.Friends;

// Wire strings of the friend routes (moved from BuddyErrorTypes): type -> HTTP status and default message.
public static class FriendErrorTypes
{
    public const string SelfRequest = "SelfRequest";
    public const string PersonNotFound = "PersonNotFound";
    public const string AlreadyFriends = "AlreadyFriends";
    // 429 {used, max, availableAt, serverNow, canUpgrade}.
    public const string FriendDailyLimit = "FriendDailyLimit";
    // 409 {waiting, max, availableAt, serverNow}.
    public const string FriendWaitingLimit = "FriendWaitingLimit";
    // 409 {availableAt, serverNow}.
    public const string FriendResendCooldown = "FriendResendCooldown";
    // 409 {max}.
    public const string FriendLimit = "FriendLimit";
    public const string CannotAddNow = "CannotAddNow";
    // 403 {until}.
    public const string FriendRequestsOnHold = "FriendRequestsOnHold";
    public const string RequestEnded = "RequestEnded";

    private static readonly Dictionary<string, (int Status, string Message)> Table = new()
    {
        [SelfRequest] = (400, "You cannot add yourself."),
        [PersonNotFound] = (404, "No one found."),
        [AlreadyFriends] = (409, "You are already friends."),
        [FriendDailyLimit] = (429, "You have used your friend requests for today."),
        [FriendWaitingLimit] = (409, "You have 20 requests waiting. Cancel one to send more."),
        [FriendResendCooldown] = (409, "You can send again later."),
        [FriendLimit] = (409, "You have 500 friends. Remove one to add more."),
        [CannotAddNow] = (409, "Could not send this request right now."),
        [FriendRequestsOnHold] = (403, "You cannot send requests right now."),
        [RequestEnded] = (409, "This request is no longer open."),
    };

    public static IReadOnlyCollection<string> All => Table.Keys;

    public static bool Has(string type) => Table.ContainsKey(type);

    public static int StatusOf(string type) => Table.TryGetValue(type, out var e) ? e.Status : 400;

    public static string MessageOf(string type) => Table.TryGetValue(type, out var e) ? e.Message : "Invalid request.";
}
