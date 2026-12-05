using System.Text.RegularExpressions;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models.Outings;

// The ONE definition of each derived truth of a Trips row, as SQL text. Arguments are an alias and PARAMETER NAMES
// ("@me"), never values: a value would turn the fragment into string-built SQL.
public static partial class OutingSql
{
    public const string TripsTable = "Trips";

    [GeneratedRegex("^[a-z][a-z0-9_]{0,15}$")]
    private static partial Regex AliasRx();

    [GeneratedRegex("^@[A-Za-z][A-Za-z0-9_]{0,30}$")]
    private static partial Regex ParamRx();

    internal static string Alias(string alias)
        => AliasRx().IsMatch(alias) ? alias : throw new ArgumentException("Not an SQL alias.", nameof(alias));

    internal static string Param(string param)
        => ParamRx().IsMatch(param) ? param : throw new ArgumentException("Not a parameter name.", nameof(param));

    // State A and the end instant not passed.
    public static string Active(string alias)
    {
        var t = Alias(alias);
        return $"({t}.\"State\" = '{OutingStates.Active}' AND {t}.\"EndsAt\" > now())";
    }

    // Counts toward a limit.
    public static string Open(string alias)
    {
        var t = Alias(alias);
        return $"({t}.\"State\" = '{OutingStates.Active}' AND {t}.\"EndsAt\" > now() AND {t}.\"LockedAt\" IS NULL)";
    }

    // Shared feed pages, destination counts, the near-me digest and public join requests use ONLY this one.
    public static string LivePublic(string alias)
    {
        var t = Alias(alias);
        return $"({t}.\"State\" = '{OutingStates.Active}' AND {t}.\"EndsAt\" > now() AND {t}.\"LockedAt\" IS NULL"
               + $" AND {t}.\"Visibility\" = '{OutingVisibilities.Public}' AND {t}.\"HiddenByAdminAt\" IS NULL)";
    }

    // OutingWriteGate: the row accepts writes.
    public static string Writable(string alias)
    {
        var t = Alias(alias);
        return $"({t}.\"State\" = '{OutingStates.Active}' AND {t}.\"LockedAt\" IS NULL AND {t}.\"HiddenByAdminAt\" IS NULL)";
    }

    // Still shown to its owner and members (a tombstone never is).
    public static string Visible(string alias)
    {
        var t = Alias(alias);
        return $"({t}.\"State\" <> '{OutingStates.Deleted}')";
    }

    public static string IsOwner(string alias, string meParam)
        => $"({Alias(alias)}.\"OwnerUserId\" = {Param(meParam)})";

    public static string IsJoined(string alias, string meParam)
    {
        var t = Alias(alias);
        return $"EXISTS (SELECT 1 FROM \"TripMembers\" oj WHERE oj.\"TripId\" = {t}.\"Id\" AND oj.\"UserId\" = {Param(meParam)}"
               + $" AND oj.\"Status\" = '{TripMemberStatuses.Joined}')";
    }

    public static string IsInvitee(string alias, string meParam)
    {
        var t = Alias(alias);
        return $"EXISTS (SELECT 1 FROM \"TripMembers\" oi WHERE oi.\"TripId\" = {t}.\"Id\" AND oi.\"UserId\" = {Param(meParam)}"
               + $" AND oi.\"Status\" = '{TripMemberStatuses.Invited}' AND oi.\"InviteExpiresAt\" > now())";
    }

    // Page read: public, or friends-only for a friend of the owner, or the caller is the owner, a Joined member or an invitee.
    public static string VisibleTo(string alias, string meParam)
    {
        var t = Alias(alias);
        var me = Param(meParam);
        return $"({t}.\"Visibility\" = '{OutingVisibilities.Public}'"
               + $" OR ({t}.\"Visibility\" = '{OutingVisibilities.Friends}' AND {FriendSql.AreFriends($"{t}.\"OwnerUserId\"", me)})"
               + $" OR {IsOwner(t, me)} OR {IsJoined(t, me)} OR {IsInvitee(t, me)})";
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,15}\\.\"[A-Za-z][A-Za-z0-9]{0,40}\"$")]
    private static partial Regex ColumnRx();

    // A parameter name, or a qualified column for set-based statements (s."UserId"). Never a value.
    private static string Operand(string value)
        => ParamRx().IsMatch(value) || ColumnRx().IsMatch(value) ? value : throw new ArgumentException("Not a parameter name or a column.", nameof(value));

    // No block either way between the caller and the owner.
    public static string NotBlocked(string alias, string meParam)
    {
        var t = Alias(alias);
        var me = Operand(meParam);
        return "NOT EXISTS (SELECT 1 FROM \"UserBlocks\" ob WHERE"
               + $" (ob.\"BlockerId\" = {me} AND ob.\"BlockedId\" = {t}.\"OwnerUserId\")"
               + $" OR (ob.\"BlockerId\" = {t}.\"OwnerUserId\" AND ob.\"BlockedId\" = {me}))";
    }

    // No block either way between the caller and any Joined member (ix_tripmembers_trip_status INCLUDE UserId).
    public static string NoBlockWithMembers(string alias, string meParam)
    {
        var t = Alias(alias);
        var me = Operand(meParam);
        return "NOT EXISTS (SELECT 1 FROM \"TripMembers\" bm JOIN \"UserBlocks\" mb"
               + $" ON (mb.\"BlockerId\" = {me} AND mb.\"BlockedId\" = bm.\"UserId\") OR (mb.\"BlockerId\" = bm.\"UserId\" AND mb.\"BlockedId\" = {me})"
               + $" WHERE bm.\"TripId\" = {t}.\"Id\" AND bm.\"Status\" = '{TripMemberStatuses.Joined}')";
    }

    // The list rule of every plan and event list; stricter than the page rule (listed implies openable).
    public static string ListOpen(string alias)
    {
        var t = Alias(alias);
        return $"({t}.\"State\" = '{OutingStates.Active}' AND {t}.\"EndsAt\" > now() AND {t}.\"LockedAt\" IS NULL"
               + $" AND {t}.\"HiddenByAdminAt\" IS NULL)";
    }

    // The non-public rows the caller may see in a list.
    public static string ListPersonal(string alias, string meParam)
    {
        var t = Alias(alias);
        var me = Param(meParam);
        return $"({t}.\"Visibility\" <> '{OutingVisibilities.Public}'"
               + $" AND (({t}.\"Visibility\" = '{OutingVisibilities.Friends}' AND {FriendSql.AreFriends($"{t}.\"OwnerUserId\"", me)})"
               + $" OR {IsOwner(t, me)} OR {IsJoined(t, me)} OR {IsInvitee(t, me)}))";
    }

    public static string ListVisible(string alias, string meParam)
    {
        var t = Alias(alias);
        return $"({ListOpen(t)} AND ({t}.\"Visibility\" = '{OutingVisibilities.Public}' OR {ListPersonal(t, meParam)}))";
    }

    public static string PersonalCandidates(string meParam, string filter, string? ownPublic = null, string? friendPublic = null)
    {
        var me = Param(meParam);
        const string columns = "t.\"Id\", t.\"OwnerUserId\", t.\"FeedAt\", t.\"CreatedAt\", t.\"MemberCount\"";
        var open = ListOpen("t");
        var nonPublic = $"t.\"Visibility\" <> '{OutingVisibilities.Public}'";
        var own = ownPublic is null ? nonPublic : $"({nonPublic} OR ({ownPublic}))";
        // A friend's public rows the shared page of this list leaves out (served by ix_trips_owner_active).
        var theirs = friendPublic is null
            ? string.Empty
            : $"""

            SELECT {columns} FROM "Friendships" pf JOIN "Trips" t ON t."OwnerUserId" = pf."FriendUserId"
              WHERE pf."UserId" = {me} AND t."Visibility" = '{OutingVisibilities.Public}' AND ({friendPublic}) AND {open} AND {filter}
            UNION
            """;
        return $"""
            (SELECT {columns} FROM "Friendships" pf JOIN "Trips" t ON t."OwnerUserId" = pf."FriendUserId"
              WHERE pf."UserId" = {me} AND t."Visibility" = '{OutingVisibilities.Friends}' AND {nonPublic} AND {open} AND {filter}
            UNION{theirs}
            SELECT {columns} FROM "Trips" t
              WHERE t."OwnerUserId" = {me} AND {open} AND {own} AND {filter}
            UNION
            SELECT {columns} FROM "TripMembers" pm JOIN "Trips" t ON t."Id" = pm."TripId"
              WHERE pm."UserId" = {me} AND (pm."Status" = '{TripMemberStatuses.Joined}'
                  OR (pm."Status" = '{TripMemberStatuses.Invited}' AND pm."InviteExpiresAt" > now()))
                AND {nonPublic} AND {open} AND {filter})
            """;
    }

    // Every lock of a Trips row: child inserts take FOR KEY SHARE on the parent, FOR UPDATE would block them.
    public const string RowLock = "FOR NO KEY UPDATE";

    // The feed index predicates (filters of ix_trips_feed_*), unqualified column names.
    public static readonly string FeedIndexFilter =
        $"\"Visibility\" = '{OutingVisibilities.Public}' AND \"State\" = '{OutingStates.Active}' AND \"LockedAt\" IS NULL AND \"HiddenByAdminAt\" IS NULL";
}

// The write gate of every route that names a trip id, and of the statements of services outside the /trips groups
// (chat send, taxi create, stay enquiry create).
public static class OutingWriteGate
{
    public const string DefaultAlias = "t";

    // True = the row accepts writes.
    public static string Predicate(string alias = DefaultAlias) => OutingSql.Writable(alias);

    // True = the gate refuses.
    public static string Refused(string alias = DefaultAlias)
    {
        var t = OutingSql.Alias(alias);
        return $"({t}.\"LockedAt\" IS NOT NULL OR {t}.\"HiddenByAdminAt\" IS NOT NULL OR {t}.\"State\" <> '{OutingStates.Active}')";
    }

    // Null = writable. A non-owner never receives a word about a subscription.
    public static string? Refusal(string state, DateTime? lockedAt, DateTime? hiddenByAdminAt, bool isOwner)
    {
        if (state == OutingStates.Deleted) return SocialErrorTypes.TripNotFound;
        if (hiddenByAdminAt is not null) return SocialErrorTypes.OutingHidden;
        if (state != OutingStates.Active) return SocialErrorTypes.TripCompleted;
        if (lockedAt is not null) return isOwner ? SocialErrorTypes.ItemLockedByPlan : SocialErrorTypes.OutingReadOnly;
        return null;
    }
}
