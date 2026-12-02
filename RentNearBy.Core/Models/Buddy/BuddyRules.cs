namespace RentNearBy.Core.Models.Buddy;

public static class BuddyTripStates
{
    public const string None = "None";
    public const string Invited = "Invited";
    public const string Joined = "Joined";
}

// A service answer: Value on success, else an error type of BuddyErrorTypes (+ optional data).
public sealed record BuddyResult<T>(T? Value, string? ErrorType = null, object? ErrorData = null)
{
    public bool Ok => ErrorType is null;

    public static BuddyResult<T> Success(T value) => new(value);

    public static BuddyResult<T> Fail(string type, object? data = null) => new(default, type, data);
}

// Pure rules of trip sharing that stayed here; the friend pair rules live in Friends/FriendRules.
public static class BuddyRules
{
    // Invite picker state: a silent decline inside its 7 days still reads Invited (no leak).
    public static string TripState(string? memberStatus, DateTime? inviteExpiresAt, DateTime? respondedAt, DateTime nowUtc) => memberStatus switch
    {
        TripMemberStatuses.Joined => BuddyTripStates.Joined,
        TripMemberStatuses.Invited when inviteExpiresAt > nowUtc => BuddyTripStates.Invited,
        TripMemberStatuses.Declined when respondedAt > nowUtc - BuddyLimits.ReinviteAfterDecline => BuddyTripStates.Invited,
        _ => BuddyTripStates.None,
    };
}
