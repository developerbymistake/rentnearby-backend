using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// Read marks, unread counts and the room head: moved verbatim out of SocialChatService.cs.
public sealed partial class SocialChatService
{
    // Unread of one member row (alias mu): counted from the messages for trip rooms, stored for direct rooms. A trip message counts
    // when the thread shows it as a message: live (not expired, whether or not the purge ran), not a system line, not the member's
    // own, not from a sender in a block with him, after his read mark, join, clear and the first live seq. Capped at 100 per room
    // through a LIMIT subquery on ix_chatmessages_live, so the badge equals the messages the page lists.
    internal const int TripUnreadCap = 100;

    private static string UnreadOf => SocialUnreadSql.Of("mu", "r");

    // ------------------------------------------------------------------ unread

    private static readonly string UnreadSql = $"""
        SELECT mu."UserId",
               COALESCE(sum({UnreadOf}) FILTER (WHERE mu."ListBucket" = '{ChatBuckets.People}'), 0)::int AS "People",
               COALESCE(sum({UnreadOf}) FILTER (WHERE mu."ListBucket" = '{ChatBuckets.Trips}'), 0)::int AS "Trips",
               COALESCE(sum({UnreadOf}) FILTER (WHERE mu."ListBucket" = '{ChatBuckets.Requests}'), 0)::int AS "Requests"
        FROM "ChatRoomMembers" mu
        JOIN "ChatRooms" r ON r."Id" = mu."RoomId"
        WHERE mu."UserId" = ANY(@users) AND mu."LeftAt" IS NULL
          AND (mu."UnreadCount" > 0 OR (mu."ListBucket" = '{ChatBuckets.Trips}' AND {SocialUnreadSql.TripMayHaveUnread("mu", "r")}))
        GROUP BY mu."UserId"
        """;

    public static async Task<Dictionary<Guid, ChatUnreadDto>> UnreadManyAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> users, CancellationToken ct = default)
    {
        if (users.Count == 0) return [];
        var rows = await db.Database.SqlQueryRaw<UnreadRow>(UnreadSql, Uuids("users", users.Distinct().ToArray())).ToListAsync(ct);
        var result = rows.ToDictionary(r => r.UserId, r => new ChatUnreadDto
        {
            People = r.People, Trips = r.Trips, Requests = r.Requests, Total = r.People + r.Trips + r.Requests,
        });
        // The official chat unread of the same users in one more statement; a user with only that gets his own entry.
        foreach (var (user, official) in await OfficialChatService.UnreadManyAsync(db, users, ct))
        {
            if (official == 0) continue;
            if (!result.TryGetValue(user, out var dto)) result[user] = dto = new ChatUnreadDto();
            dto.Official = official;
            dto.Total += official;
        }
        return result;
    }

    public static async Task<ChatUnreadDto> UnreadAsync(ApplicationDbContext db, Guid me, CancellationToken ct = default)
        => (await UnreadManyAsync(db, [me], ct)).GetValueOrDefault(me) ?? new ChatUnreadDto();

    // Group ticks, per recipient: the lowest read mark among the live members he can see (a member in a block with him is left
    // out, his own mark counts: a sender's own send lifts it past his message). Recipients in a block with the reader are skipped.
    private static readonly string TripReadFloorSql = $"""
        SELECT x."UserId",
               (SELECT min(m."LastReadSeq") FROM "ChatRoomMembers" m
                WHERE m."RoomId" = @room AND m."LeftAt" IS NULL
                  AND (m."UserId" = x."UserId" OR NOT {BlockedEitherWay("x.\"UserId\"", "m.\"UserId\"")})) AS "Floor"
        FROM "ChatRoomMembers" x
        WHERE x."RoomId" = @room AND x."LeftAt" IS NULL AND x."UserId" <> @me AND {MemberOf("x.\"RoomId\"")}
          AND NOT {BlockedEitherWay("@me", "x.\"UserId\"")}
        """;

    // One DmRead to each other member whose own floor moved past the reader's old mark.
    private async Task AddTripReadAsync(Guid reader, Guid roomId, long readBefore, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<FloorRow>(TripReadFloorSql, Uuid("me", reader), Uuid("room", roomId)).ToListAsync(ct);
        afterCommit.AddRange(TripReadEvents(reader, roomId, readBefore, rows.Select(x => (x.UserId, x.Floor))));
    }

    internal static List<SocialHubEvent> TripReadEvents(Guid reader, Guid roomId, long readBefore, IEnumerable<(Guid UserId, long Floor)> floors)
        => floors.Where(x => x.UserId != reader && x.Floor > readBefore)
            .Select(x => new SocialHubEvent(x.UserId, SocialHubEventNames.DmRead, new { roomId, userId = reader, seq = x.Floor })).ToList();

    // The reader's own devices: the stored read mark and the room's unread now. The device that read ignores it by seq.
    internal static SocialHubEvent SelfReadEvent(Guid reader, Guid roomId, long seq, int unread)
        => new(reader, SocialHubEventNames.DmSelfRead, new { roomId, seq, unread });

    private static readonly string RoomUnreadSql = $"""
        SELECT {UnreadOf} AS "Value"
        FROM "ChatRoomMembers" mu JOIN "ChatRooms" r ON r."Id" = mu."RoomId"
        WHERE mu."RoomId" = @room AND mu."UserId" = @me AND mu."LeftAt" IS NULL
        """;

    private static readonly string ReadSql = $"""
        WITH old AS (SELECT o."LastReadSeq" FROM "ChatRoomMembers" o WHERE o."RoomId" = @room AND o."UserId" = @me)
        UPDATE "ChatRoomMembers" m
        SET "LastReadSeq" = GREATEST(m."LastReadSeq", LEAST(@seq, (SELECT r."LastSeq" FROM "ChatRooms" r WHERE r."Id" = m."RoomId"))),
            "UnreadCount" = CASE WHEN (SELECT r."Kind" FROM "ChatRooms" r WHERE r."Id" = m."RoomId") = '{ChatKinds.Trip}' THEN 0
                            ELSE (SELECT count(*)::int FROM "ChatMessages" x
                             WHERE x."RoomId" = m."RoomId" AND x."ExpiresAt" > now() AND x."Seq" > m."JoinedSeq"
                               AND x."Seq" > GREATEST(m."LastReadSeq", LEAST(@seq, (SELECT r."LastSeq" FROM "ChatRooms" r WHERE r."Id" = m."RoomId")))
                               AND (x."SenderId" IS NULL OR x."SenderId" <> @me)) END
        WHERE m."RoomId" = @room AND m."UserId" = @me AND m."LeftAt" IS NULL AND {SeekerSql}
        RETURNING m."LastReadSeq" AS "Seq",
                  (SELECT old."LastReadSeq" FROM old) AS "ReadBefore",
                  (SELECT r."Kind" FROM "ChatRooms" r WHERE r."Id" = m."RoomId") AS "Kind",
                  (SELECT r."Status" FROM "ChatRooms" r WHERE r."Id" = m."RoomId") AS "Status",
                  (SELECT x."UserId" FROM "ChatRoomMembers" x WHERE x."RoomId" = m."RoomId" AND x."UserId" <> @me AND x."LeftAt" IS NULL LIMIT 1) AS "PeerId",
                  (SELECT r."BlockedAt" FROM "ChatRooms" r WHERE r."Id" = m."RoomId") AS "BlockedAt"
        """;

    public async Task<BuddyResult<ChatUnreadDto>> ReadAsync(Guid me, Guid roomId, long seq, CancellationToken ct = default)
    {
        afterCommit.Clear();
        var r = (await db.Database.SqlQueryRaw<ReadRow>(ReadSql, Uuid("me", me), Uuid("room", roomId), Long("seq", Math.Max(0, seq))).ToListAsync(ct))
            .FirstOrDefault();
        if (r is null) return BuddyResult<ChatUnreadDto>.Fail(SocialErrorTypes.RoomNotFound);
        ChatUnreadCache.Invalidate(me);
        // The mark is stored: what follows (peer ticks, the self event, the unread push) must not die with a dropped socket.
        // The mark did not move (a repeat or an older seq): the first call may have lost its fan-out after the commit, so a repeat
        // sends the events again, at most ReadRepeatMax per window per room and reader; beyond that it is the cheap unread-only path.
        var repeat = r.Seq <= r.ReadBefore;
        if (repeat && !await ReadRepeatAllowedAsync(me, roomId))
            return BuddyResult<ChatUnreadDto>.Success(await UnreadAsync(db, me, CancellationToken.None));
        // A Request room never tells the starter it was read.
        if (r.Kind == ChatKinds.Direct && r.Status == ChatRoomStatuses.Active && r.PeerId is { } peer && r.BlockedAt is null)
            afterCommit.Add(new SocialHubEvent(peer, SocialHubEventNames.DmRead, new { roomId, userId = me, seq = r.Seq }));
        if (r.Kind == ChatKinds.Trip) await AddTripReadAsync(me, roomId, RepeatReadBefore(r.Seq, r.ReadBefore), CancellationToken.None);
        var unread = (await db.Database.SqlQueryRaw<int>(RoomUnreadSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(CancellationToken.None)).FirstOrDefault();
        afterCommit.Add(SelfReadEvent(me, roomId, r.Seq, unread));
        afterCommit.UnreadFor([me]);
        await afterCommit.FlushAsync(CancellationToken.None);
        return BuddyResult<ChatUnreadDto>.Success(await UnreadAsync(db, me, CancellationToken.None));
    }

    internal const int ReadRepeatMax = 4;
    internal static readonly TimeSpan ReadRepeatWindow = TimeSpan.FromSeconds(30);

    // The old mark the trip tick events are measured from: the real one after a move; after a repeat one below the stored mark, which
    // re-sends exactly the floors the reader's own mark holds up.
    internal static long RepeatReadBefore(long seq, long readBefore) => seq <= readBefore ? Math.Max(0, seq - 1) : readBefore;

    private async Task<bool> ReadRepeatAllowedAsync(Guid me, Guid roomId)
    {
        try
        {
            return (await limiter.CheckAsync($"chat:readrepeat:{roomId:N}:{me:N}", ReadRepeatMax, ReadRepeatWindow)).IsAllowed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Read repeat gate failed for room {RoomId}", roomId);
            return false;
        }
    }

    // Trip rooms: the lowest read mark of the OTHER live members, a member in a block with the caller left out (null = nobody else).
    // A joiner starts at the seq of his join. FirstLiveSeq = the first seq this member can see; Now = the database clock.
    private static readonly string RoomHeadSql = $"""
        SELECT r."LastSeq" AS "Seq", r."Kind", r."Status", now() AS "ServerNow",
               (SELECT GREATEST(r."FirstLiveSeq", fm."JoinedSeq" + 1, fm."ClearedUpToSeq" + 1) FROM "ChatRoomMembers" fm
                WHERE fm."RoomId" = r."Id" AND fm."UserId" = @me) AS "FirstLiveSeq",
               (CASE WHEN r."Kind" = '{ChatKinds.Trip}'
                     THEN (SELECT min(t."LastReadSeq") FROM "ChatRoomMembers" t WHERE t."RoomId" = r."Id" AND t."UserId" <> @me AND t."LeftAt" IS NULL
                             AND NOT {BlockedEitherWay("@me", "t.\"UserId\"")})
                     ELSE (SELECT x."LastReadSeq" FROM "ChatRoomMembers" x WHERE x."RoomId" = r."Id" AND x."UserId" <> @me LIMIT 1)
                END) AS "PeerLastReadSeq"
        FROM "ChatRooms" r WHERE r."Id" = @room AND {MemberOf("r.\"Id\"")}
        """;

    private sealed class FloorRow
    {
        public Guid UserId { get; set; }
        public long Floor { get; set; }
    }

    private sealed class ReadRow
    {
        public long Seq { get; set; }
        public long ReadBefore { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public Guid? PeerId { get; set; }
        public DateTime? BlockedAt { get; set; }
    }

    private sealed class HeadRow
    {
        public long Seq { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTime ServerNow { get; set; }
        public long? FirstLiveSeq { get; set; }
        public long? PeerLastReadSeq { get; set; }
    }

    private sealed class UnreadRow
    {
        public Guid UserId { get; set; }
        public int People { get; set; }
        public int Trips { get; set; }
        public int Requests { get; set; }
    }
}
