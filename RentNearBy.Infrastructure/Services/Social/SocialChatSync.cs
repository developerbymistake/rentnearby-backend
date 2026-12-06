using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// The ONE unread formula of a member row (stored for direct rooms, computed for trip rooms). The room list, the unread totals and the
// sync heads all build their SQL from this fragment, so a count can never differ between screens.
public static class SocialUnreadSql
{
    // Trip rooms: a count of the messages the thread lists (live, not a system line, not own, not from a blocked sender, after the
    // read mark, join, clear and first live seq), capped per room through a LIMIT subquery on ix_chatmessages_live
    // (RoomId, Seq) INCLUDE (ExpiresAt, SenderId) WHERE SystemKind IS NULL. The block probe runs only for a member who has a block row.
    // Necessary condition of a trip room's unread (no query): a counted message has Seq above the same floor Of() uses and Seq is at
    // most LastSeq, so a room whose head is not above the floor has none. Cheap, so the planner runs it before the correlated count
    // and only candidate rooms are counted.
    public static string TripMayHaveUnread(string member = "mu", string room = "r")
        => $"""{room}."LastSeq" > GREATEST({member}."LastReadSeq", {member}."JoinedSeq", {member}."ClearedUpToSeq", {room}."FirstLiveSeq" - 1)""";

    public static string Of(string member = "mu", string room = "r") => $"""
        (CASE WHEN {room}."Kind" = '{ChatKinds.Trip}' THEN
              (SELECT count(*) FROM (
                 SELECT 1 FROM "ChatMessages" ux
                 WHERE ux."RoomId" = {room}."Id"
                   AND ux."Seq" > GREATEST({member}."LastReadSeq", {member}."JoinedSeq", {member}."ClearedUpToSeq", {room}."FirstLiveSeq" - 1)
                   AND ux."SystemKind" IS NULL AND ux."ExpiresAt" > now()
                   AND (ux."SenderId" IS NULL OR (ux."SenderId" <> {member}."UserId"
                        AND (CASE WHEN EXISTS (SELECT 1 FROM "UserBlocks" ua WHERE ua."BlockerId" = {member}."UserId")
                                    OR EXISTS (SELECT 1 FROM "UserBlocks" ua WHERE ua."BlockedId" = {member}."UserId")
                                  THEN NOT {BlockedEitherWay($"{member}.\"UserId\"", "ux.\"SenderId\"")}
                                  ELSE TRUE END)))
                 LIMIT {SocialChatService.TripUnreadCap}) uq)::int
              ELSE {member}."UnreadCount" END)
        """;
}

// Pure rules of the sync cursor: parse, overlap, caps.
public static class SocialChatSyncRules
{
    public const int MaxHeads = 200;
    public const int InitialHeads = 100;

    // A send stamps LastMessageAt inside the room lock (lock_timeout 1 s) and commits a little later: the cursor trails the server
    // clock by this much so a late commit is still listed by the next call. Heads are idempotent, so a repeat costs nothing.
    public static readonly TimeSpan Overlap = TimeSpan.FromSeconds(60);

    // A cursor older than this reads as no cursor (the client reloads its list anyway).
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(7);

    private const int MaxCursorLength = 80;

    public enum CursorKind { None, Since, Invalid }

    // AfterRoom is the tie-break of a paging cursor: the next page starts after (Since, AfterRoom), so rooms sharing one change time
    // can never hold the cursor in place. A clock cursor has no room.
    public readonly record struct Parsed(CursorKind Kind, DateTime? Since, Guid? AfterRoom = null);

    // "<iso utc>" (clock cursor) or "<iso utc>~<room id N>" (paging cursor); opaque to the client.
    public static string MakeCursor(DateTime utc, Guid? room = null)
        => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)
           + (room is { } r ? "~" + r.ToString("N") : "");

    public static bool IsWellFormed(string? since) => Parse(since, DateTime.UtcNow).Kind != CursorKind.Invalid;

    public static Parsed Parse(string? since, DateTime serverNowUtc)
    {
        if (string.IsNullOrWhiteSpace(since)) return new(CursorKind.None, null);
        var text = since.Trim();
        if (text.Length > MaxCursorLength) return new(CursorKind.Invalid, null);
        Guid? room = null;
        var cut = text.IndexOf('~');
        if (cut >= 0)
        {
            if (!Guid.TryParseExact(text[(cut + 1)..], "N", out var g)) return new(CursorKind.Invalid, null);
            room = g;
            text = text[..cut];
        }
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return new(CursorKind.Invalid, null);
        var utc = at.UtcDateTime;
        if (utc > serverNowUtc) { utc = serverNowUtc; room = null; }
        return serverNowUtc - utc > Lookback ? new(CursorKind.None, null) : new(CursorKind.Since, utc, room);
    }

    // The cursor to hand back: the last listed change while pages remain (rooms come oldest first), else the clock minus the overlap.
    public static DateTime NextCursor(DateTime serverNowUtc, bool hasMore, DateTime? lastChangeUtc)
        => hasMore && lastChangeUtc is { } last ? last : serverNowUtc - Overlap;
}

public sealed class SocialChatSync(ApplicationDbContext db, ISeekerLimits seekerLimits, IDirectTextQuota directQuota) : ISocialChatSync
{
    // A room changed when anything the head shows moved: a message, a join, a leave or removal, a decline, the outing's lock /
    // hide / completion / send mode (all stamp Trips.UpdatedAt), or the completed outing's chat window closing (48 h, only once it
    // has passed). A member who left sees only his own leave: the room's later messages never move his cursor. A decline moves only
    // the declining side, never the starter (who must not learn of it).
    internal static readonly string ChangedAt = $"""
        GREATEST((CASE WHEN mm."LeftAt" IS NULL THEN GREATEST(COALESCE(r."LastMessageAt", r."CreatedAt"), mm."SortAt") ELSE mm."LeftAt" END),
                 (CASE WHEN r."RequestedByUserId" IS DISTINCT FROM mm."UserId" THEN r."DeclinedAt" END), r."BlockedAt", t."UpdatedAt",
                 (CASE WHEN t."CompletedAt" + {Interval(OutingLimits.ChatAfterEnd)} <= now() THEN t."CompletedAt" + {Interval(OutingLimits.ChatAfterEnd)} END))
        """;

    // Only rows of the caller (mm."UserId" = @me): a room he never joined has no row. A room he left or was removed from stays so its
    // head carries the left lock; a room he deleted from his list stays out.
    internal const string MineSql = $"""mm."UserId" = @me AND (mm."ListBucket" <> '{ChatBuckets.Hidden}' OR mm."LeftAt" IS NOT NULL)""";

    private const string FilterToken = "@@filter@@";

    internal static readonly string HeadsSql = $"""
        SELECT r."Id" AS "RoomId", r."Kind", r."Status", r."RequestedByUserId", r."LastSeq", r."LastMessageAt", r."OnlyOwnerSends",
               t."OwnerUserId" AS "TripOwnerId", mm."LeftAt", mm."SentCount", {SocialUnreadSql.Of("mm", "r")} AS "UnreadCount",
               {SocialChatService.TripReadOnlySql} AS "ReadOnly", {ChangedAt} AS "ChangedAt",
               (CASE WHEN mm."LeftAt" IS NULL OR r."Kind" <> '{ChatKinds.Trip}' THEN NULL
                     WHEN EXISTS (SELECT 1 FROM "TripMembers" gm WHERE gm."TripId" = r."TripId" AND gm."UserId" = mm."UserId" AND gm."Status" = '{TripMemberStatuses.Removed}') THEN '{ChatLockReasons.Removed}'
                     WHEN t."State" = '{OutingStates.Deleted}' AND NOT EXISTS (SELECT 1 FROM "TripMembers" gm WHERE gm."TripId" = r."TripId" AND gm."UserId" = mm."UserId" AND gm."Status" = '{TripMemberStatuses.Left}') THEN '{ChatLockReasons.Closed}'
                     ELSE '{ChatLockReasons.Left}' END) AS "GoneReason"
        FROM "ChatRoomMembers" mm
        JOIN "ChatRooms" r ON r."Id" = mm."RoomId"
        LEFT JOIN "Trips" t ON t."Id" = r."TripId"
        WHERE {MineSql} AND ({FilterToken})
        """;

    // Two stages: the inner statement only picks and orders the changed room ids (no counts, no outing probe) and cuts them to @take;
    // the unread count and the probes of HeadsSql then run on those few rows only. Both pages order by ChangedAt (a trip room's member
    // SortAt is its join time, so it would hide an active room); a paging cursor carries the room id so rooms sharing one change time
    // cannot hold it in place.
    internal static string SqlFor(bool since, bool afterRoom = false)
    {
        var filter = !since ? "true" : afterRoom ? $"({ChangedAt}, r.\"Id\") > (@since, @after)" : $"{ChangedAt} >= @since";
        var order = since ? "ASC" : "DESC";
        var pick = $"{ChangedAt} {order}, r.\"Id\" {order}";
        var ids = $"""
            mm."RoomId" IN (SELECT mm."RoomId" FROM "ChatRoomMembers" mm JOIN "ChatRooms" r ON r."Id" = mm."RoomId"
                            LEFT JOIN "Trips" t ON t."Id" = r."TripId"
                            WHERE {MineSql} AND ({filter}) ORDER BY {pick} LIMIT @take)
            """;
        return HeadsSql.Replace(FilterToken, ids) + $" ORDER BY \"ChangedAt\" {order}, r.\"Id\" {order}";
    }

    public async Task<ChatSyncDto> SyncAsync(Guid me, string? since, CancellationToken ct = default)
    {
        // The clock is read before the heads: anything committed after it is covered by the overlap of the next cursor.
        var now = Utc((await db.Database.SqlQueryRaw<DateTime>("""SELECT clock_timestamp() AS "Value" """).ToListAsync(ct)).First());
        var parsed = SocialChatSyncRules.Parse(since, now);
        var withSince = parsed.Since is not null;
        var cap = withSince ? SocialChatSyncRules.MaxHeads : SocialChatSyncRules.InitialHeads;
        var ps = new List<object> { Uuid("me", me), Int("take", cap + 1) };
        if (parsed.Since is { } at) ps.Add(At("since", at));
        if (parsed.AfterRoom is { } after) ps.Add(Uuid("after", after));
        var rows = await db.Database.SqlQueryRaw<SyncRow>(SqlFor(withSince, parsed.AfterRoom is not null), ps.ToArray()).ToListAsync(ct);
        var hasMore = withSince && rows.Count > cap;
        var page = rows.Take(cap).ToList();
        var limits = await seekerLimits.GetAsync(me, ct);
        var spent = page.Any(r => r.Kind == ChatKinds.Direct) && !SocialChatService.DirectFree(limits) && await directQuota.SpentAsync(me, ct);
        return new ChatSyncDto
        {
            ServerNow = now,
            Cursor = hasMore && page.Count > 0
                ? SocialChatSyncRules.MakeCursor(Utc(page[^1].ChangedAt), page[^1].RoomId)
                : SocialChatSyncRules.MakeCursor(SocialChatSyncRules.NextCursor(now, false, null)),
            HasMore = hasMore,
            Heads = page.Select(r => ToHead(r, me, limits.IsPlus, SocialChatService.TripFree(limits), SocialChatService.DirectFree(limits), spent)).ToList(),
        };
    }

    // The same status, lock and unread rules as ChatRoomDto (SocialChatService.ToRoom), without the people and face joins.
    internal static SyncRoomHeadDto ToHead(SyncRow r, Guid me, bool isPlus, bool groupChat, bool directFree, bool directSpent)
    {
        var direct = r.Kind == ChatKinds.Direct;
        var iStarted = direct && r.RequestedByUserId == me;
        var trip = r.Kind == ChatKinds.Trip;
        var locked = SocialChatService.LockOf(r.Kind, r.Status, iStarted, r.LastSeq, r.LeftAt != null, isPlus, groupChat, r.SentCount, directFree,
            ownerOnly: trip && r.OnlyOwnerSends && r.TripOwnerId != me, readOnly: trip && r.ReadOnly, directSpent: direct && directSpent);
        return new SyncRoomHeadDto
        {
            RoomId = r.RoomId,
            LastSeq = r.LeftAt != null ? 0 : r.LastSeq,
            Unread = r.LeftAt != null ? 0 : r.UnreadCount,
            Status = r.Status == ChatRoomStatuses.Declined ? ChatRoomStatuses.Request : r.Status,
            Lock = locked,
            LockReason = trip && locked == ChatLocks.Left ? r.GoneReason ?? ChatLockReasons.Left : null,
            LastMessageAt = r.LeftAt is { } left ? Utc(left) : r.LastMessageAt is { } at ? Utc(at) : null,
        };
    }

    internal sealed class SyncRow
    {
        public Guid RoomId { get; set; }
        public string Kind { get; set; } = ChatKinds.Direct;
        public string Status { get; set; } = ChatRoomStatuses.Active;
        public Guid? RequestedByUserId { get; set; }
        public long LastSeq { get; set; }
        public DateTime? LastMessageAt { get; set; }
        public bool OnlyOwnerSends { get; set; }
        public Guid? TripOwnerId { get; set; }
        public DateTime? LeftAt { get; set; }
        public int SentCount { get; set; }
        public int UnreadCount { get; set; }
        public bool ReadOnly { get; set; }
        public string? GoneReason { get; set; }
        public DateTime ChangedAt { get; set; }
    }
}
