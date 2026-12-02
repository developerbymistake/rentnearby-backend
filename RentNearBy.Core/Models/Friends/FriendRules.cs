using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Friends;

public sealed record FriendRequestFacts(Guid Id, Guid FromUserId, string Status, DateTime CreatedAt, DateTime ExpiresAt, bool BlockedSender);

public sealed record FriendRelation(string State, Guid? RequestId, DateTime? AvailableAt);

// Pure rules of the friend pair (06 section 3.1). The pair state is computed, never stored.
public static class FriendRules
{
    // Runs the find statement with this value when the text is not a username, so every "No one found" costs the same.
    public const string ImpossibleUsername = "Bakhli#00000000";

    public static readonly Guid UserReasonOtherId = Guid.Parse("c2000000-0000-0000-0000-000000000004");

    // Trimmed, prefix matched without letter case, stored form "Bakhli#" + 8 digits; null = not a username.
    public static string? NormalizeFind(string? query)
    {
        var text = query?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length != Usernames.Prefix.Length + Usernames.DigitCount) return null;
        if (!text.StartsWith(Usernames.Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var stored = Usernames.Prefix + text[Usernames.Prefix.Length..];
        return Usernames.IsValid(stored) ? stored : null;
    }

    // Declined, or closed by a block of the sender: the sender still sees "requested" until ExpiresAt (silent decline).
    public static bool IsSilent(string status, bool blockedSender)
        => status == FriendRequestStatuses.Declined || (status == FriendRequestStatuses.ClosedByBlock && blockedSender);

    public static bool IsWaitingForSender(FriendRequestFacts r, DateTime nowUtc)
        => r.ExpiresAt > nowUtc && (r.Status == FriendRequestStatuses.Pending || IsSilent(r.Status, r.BlockedSender));

    // 30 days from CreatedAt after any end (declined, expired, cancelled, block-closed); accepted and deletion-closed never cool down.
    public static DateTime? CooldownUntil(FriendRequestFacts? mine, DateTime nowUtc)
    {
        if (mine is null || IsWaitingForSender(mine, nowUtc)) return null;
        if (mine.Status is FriendRequestStatuses.Accepted or FriendRequestStatuses.ClosedByDeletion) return null;
        var until = mine.CreatedAt + FriendLimits.ResendCooldown;
        return until > nowUtc ? until : null;
    }

    public static bool InCooldown(FriendRequestFacts? mine, DateTime nowUtc) => CooldownUntil(mine, nowUtc) is not null;

    public static FriendRelation Relation(Guid callerId, Guid personId, bool areFriends, FriendRequestFacts? myLatest, Guid? theirPendingId, DateTime nowUtc)
    {
        if (callerId == personId) return new(FriendStates.Self, null, null);
        if (areFriends) return new(FriendStates.Friends, null, null);
        if (myLatest is not null && IsWaitingForSender(myLatest, nowUtc)) return new(FriendStates.Requested, myLatest.Id, null);
        if (theirPendingId is { } theirs) return new(FriendStates.Received, theirs, null);
        if (CooldownUntil(myLatest, nowUtc) is { } until) return new(FriendStates.Cooldown, null, until);
        return new(FriendStates.None, null, null);
    }

    // Sent list: waiting while open or silent before ExpiresAt, else ended (shown 7 days after ExpiresAt).
    public static string SentState(DateTime expiresAt, DateTime nowUtc) => expiresAt > nowUtc ? FriendSentStates.Waiting : FriendSentStates.Ended;

    public static bool ShownInSent(string status, bool blockedSender, DateTime expiresAt, DateTime nowUtc)
        => (status is FriendRequestStatuses.Pending or FriendRequestStatuses.Declined or FriendRequestStatuses.Expired
            || (status == FriendRequestStatuses.ClosedByBlock && blockedSender))
           && expiresAt > nowUtc - FriendLimits.EndedSentShownFor;

    // The daily cap of the caller: the plan key, and min(3, key) while the account is under 24 hours old.
    public static int DailyMax(int planValue, DateTime accountCreatedAtUtc, DateTime nowUtc)
        => nowUtc - accountCreatedAtUtc < OutingLimits.NewAccountFor
            ? Math.Min(OutingLimits.NewAccountFriendRequests, planValue)
            : planValue;

    // Rolling 24 h window: "used" = requests created by me in the last 24 h (any status, so send + cancel cannot farm).
    // oldestInWindow = the oldest of the newest `max` rows; the next request is allowed 24 h after it.
    public static DateTime? DailyAvailableAt(int used, int max, DateTime? oldestInWindow, DateTime nowUtc)
        => OutingClock.AvailableAt(oldestInWindow, used, max, nowUtc);

    // Waiting cap: frees when the oldest waiting request of mine ends.
    public static DateTime? WaitingFreesAt(int waiting, DateTime? oldestWaitingExpiresAt)
        => waiting >= FriendLimits.MaxWaitingSent ? oldestWaitingExpiresAt : null;

    // Admin hold: null clears; else in the future and at most 365 days ahead.
    public static bool IsValidHold(DateTime? until, DateTime nowUtc)
        => until is null || (until.Value > nowUtc && until.Value <= nowUtc + FriendLimits.MaxAdminHold);

    // The report note is kept only for the reason Other.
    public static string ReportDetails(Guid reasonId, string? note)
        => reasonId == UserReasonOtherId ? (note?.Trim() ?? string.Empty) : string.Empty;
}
