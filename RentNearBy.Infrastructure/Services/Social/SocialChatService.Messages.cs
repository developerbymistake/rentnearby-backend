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

// Room list, room cards and the messages page: moved verbatim out of SocialChatService.cs.
public sealed partial class SocialChatService
{
    // ------------------------------------------------------------------ rooms

    // Both face arrays read the same members in the same order (photo first), so photo i and name i are one person. A member in
    // a block with the caller is left out.
    private static readonly string FacesFrom = $"""
        FROM "ChatRoomMembers" x JOIN "Users" u2 ON u2."Id" = x."UserId"
                     WHERE x."RoomId" = r."Id" AND x."LeftAt" IS NULL AND x."UserId" <> @me AND r."Kind" = '{ChatKinds.Trip}'
                       AND NOT {BlockedEitherWay("@me", "x.\"UserId\"")}
                     ORDER BY (NULLIF(btrim(u2."ProfilePhotoUrl"), '') IS NULL), x."JoinedSeq", x."UserId" LIMIT {SocialLimits.RoomFacesMax}
        """;

    internal static readonly string RoomSelect = $"""
        SELECT r."Id" AS "RoomId", r."Kind", r."Status", r."RequestedByUserId", r."LastSeq",
               (CASE WHEN EXISTS (SELECT 1 FROM "ChatMessages" lp WHERE lp."RoomId" = r."Id" AND lp."Seq" = r."LastSeq" AND lp."ExpiresAt" > now())
                     THEN r."LastPreview" END) AS "LastPreview", r."LastMessageAt", r."TripId",
               r."BlockedAt", r."OnlyOwnerSends", t."OwnerUserId" AS "TripOwnerId", COALESCE(ou."Name", '') AS "TripOwnerName",
               mm."LastReadSeq", {SocialUnreadSql.Of("mm", "r")} AS "UnreadCount", mm."SortAt", mm."LeftAt", mm."SentCount", mm."Muted",
               (CASE WHEN r."Kind" = '{ChatKinds.Trip}' THEN COALESCE(r."LastMessageAt", r."CreatedAt") ELSE mm."SortAt" END) AS "ListAt",
               peer."Id" AS "PeerId", COALESCE(peer."Name", '') AS "PeerName",
               (CASE WHEN peer."Id" IS NOT NULL AND {FriendSql.AreFriends("@me", "peer.\"Id\"")} THEN peer."Username" END) AS "PeerUsername",
               EXISTS (SELECT 1 FROM "ChatMessages" lm WHERE lm."RoomId" = r."Id" AND lm."Seq" = r."LastSeq" AND lm."SenderId" IS NOT NULL
                       AND lm."SenderId" <> @me AND {BlockedEitherWay("@me", "lm.\"SenderId\"")}) AS "LastSenderBlocked",
               peer."ProfilePhotoUrl" AS "PeerPhoto", pp."HomeCityName" AS "PeerHomeCity", pp."Gender" AS "PeerGender", pm."LastReadSeq" AS "PeerLastReadSeq",
               (peer."Id" IS NOT NULL AND {FriendSql.AreFriends("@me", "peer.\"Id\"")}) AS "PeerIsFriend",
               t."Title" AS "TripTitle", t."Kind" AS "TripKind", {TripReadOnlySql} AS "ReadOnly",
               (CASE WHEN mm."LeftAt" IS NULL OR r."Kind" <> '{ChatKinds.Trip}' THEN NULL
                     WHEN EXISTS (SELECT 1 FROM "TripMembers" gm WHERE gm."TripId" = r."TripId" AND gm."UserId" = mm."UserId" AND gm."Status" = '{TripMemberStatuses.Removed}') THEN '{ChatLockReasons.Removed}'
                     WHEN t."State" = '{OutingStates.Deleted}' AND NOT EXISTS (SELECT 1 FROM "TripMembers" gm WHERE gm."TripId" = r."TripId" AND gm."UserId" = mm."UserId" AND gm."Status" = '{TripMemberStatuses.Left}') THEN '{ChatLockReasons.Closed}'
                     ELSE '{ChatLockReasons.Left}' END) AS "GoneReason",
               (SELECT count(*) FROM "ChatRoomMembers" x WHERE x."RoomId" = r."Id" AND x."LeftAt" IS NULL)::int AS "MemberCount",
               t."CityKey" AS "TripCityKey",
               ARRAY(SELECT u2."ProfilePhotoUrl" {FacesFrom}) AS "MemberPhotos",
               ARRAY(SELECT COALESCE(u2."Name", '') {FacesFrom}) AS "MemberNames"
        FROM "ChatRoomMembers" mm
        JOIN "ChatRooms" r ON r."Id" = mm."RoomId"
        LEFT JOIN "ChatRoomMembers" pm ON r."Kind" = '{ChatKinds.Direct}' AND pm."RoomId" = r."Id" AND pm."UserId" <> @me
        LEFT JOIN "Users" peer ON peer."Id" = pm."UserId"
        LEFT JOIN "UserProfiles" pp ON pp."UserId" = peer."Id"
        LEFT JOIN "Trips" t ON t."Id" = r."TripId"
        LEFT JOIN "Users" ou ON ou."Id" = t."OwnerUserId"
        WHERE mm."UserId" = @me
        """;

    private const string ListFilter = """ AND mm."ListBucket" = @bucket""";
    internal const string ListKeyset = """ AND (mm."SortAt", mm."RoomId") < (@at, @id)""";
    internal const string ListOrder = """ ORDER BY mm."SortAt" DESC, mm."RoomId" DESC LIMIT @take""";
    // Trip rooms are ordered by the room's last message (a send never writes the members' SortAt).
    private const string TripKeyset = """ AND (COALESCE(r."LastMessageAt", r."CreatedAt"), r."Id") < (@at, @id)""";
    private const string TripOrder = """ ORDER BY COALESCE(r."LastMessageAt", r."CreatedAt") DESC, r."Id" DESC LIMIT @take""";
    private const string ByIdFilter = """ AND r."Id" = @room""";
    private const string ByTripFilter = """ AND r."TripId" = @trip AND r."Kind" = 'T'""";

    // The Unread chip, the Friends chip and the name search, inside the caller's own bucket rows. Unread is the DTO's
    // Unread > 0 (a left room has none); the search matches the peer's name, for trips the title of a room not left.
    internal static string RoomsSql(string bucket, bool after, bool unread = false, bool friends = false, bool search = false)
    {
        var trips = bucket == ChatBuckets.Trips;
        var filter = ListFilter;
        if (unread)
            filter += $""" AND (r."Kind" <> '{ChatKinds.Trip}' OR {SocialUnreadSql.TripMayHaveUnread("mm", "r")}) AND mm."LeftAt" IS NULL AND {SocialUnreadSql.Of("mm", "r")} > 0""";
        if (friends && !trips) filter += $""" AND peer."Id" IS NOT NULL AND {FriendSql.AreFriends("@me", "peer.\"Id\"")}""";
        if (search) filter += trips ? """ AND mm."LeftAt" IS NULL AND t."Title" ILIKE @q""" : """ AND peer."Name" ILIKE @q""";
        return RoomSelect + filter + (!after ? string.Empty : trips ? TripKeyset : ListKeyset) + (trips ? TripOrder : ListOrder);
    }

    public async Task<RoomsPageDto> RoomsAsync(Guid me, string bucket, (DateTime At, Guid Id)? cursor, int limit, CancellationToken ct = default,
        bool unread = false, bool friends = false, string? q = null)
    {
        var ps = new List<object> { Uuid("me", me), Text("bucket", bucket), Int("take", limit + 1) };
        if (cursor is { } c)
        {
            ps.Add(At("at", c.At));
            ps.Add(Uuid("id", c.Id));
        }
        var trips = bucket == ChatBuckets.Trips;
        var like = ListSearch.Pattern(q);
        if (like is not null) ps.Add(Text("q", like));
        var sql = RoomsSql(bucket, cursor is not null, unread, friends, like is not null);
        var rows = await db.Database.SqlQueryRaw<RoomRow>(sql, ps.ToArray()).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var limits = await seekerLimits.GetAsync(me, ct);
        var spent = !trips && await DirectSpentAsync(me, limits, ct);
        var freeText = trips ? null : FreeTextOf(limits, spent);
        return new RoomsPageDto
        {
            Items = page.Select(r => ToRoom(r, me, limits.IsPlus, TripFree(limits), DirectFree(limits), spent, freeText)).ToList(),
            NextCursor = KeysetCursor.EncodeLast(page, rows.Count > limit, r => r.ListAt, r => r.RoomId),
            Unread = await ChatUnreadCache.GetAsync(me, c => UnreadAsync(db, me, c), ct),
            FreeText = freeText,
        };
    }

    public async Task<ChatRoomDto?> RoomAsync(Guid me, Guid roomId, CancellationToken ct = default)
    {
        var limits = await seekerLimits.GetAsync(me, ct);
        return await RoomAsync(me, roomId, limits, null, ct);
    }

    private async Task<ChatRoomDto?> RoomAsync(Guid me, Guid roomId, SeekerLimits limits, bool? directSpent, CancellationToken ct)
    {
        var r = (await db.Database.SqlQueryRaw<RoomRow>(RoomSelect + ByIdFilter, Uuid("me", me), Uuid("room", roomId)).ToListAsync(ct)).FirstOrDefault();
        if (r is null) return null;
        var direct = r.Kind == ChatKinds.Direct;
        var spent = direct && (directSpent ?? await DirectSpentAsync(me, limits, ct));
        return ToRoom(r, me, limits.IsPlus, TripFree(limits), DirectFree(limits), spent, direct ? FreeTextOf(limits, spent) : null);
    }

    public async Task<ChatRoomDto?> TripRoomAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        var r = (await db.Database.SqlQueryRaw<RoomRow>(RoomSelect + ByTripFilter, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct)).FirstOrDefault();
        if (r is null) return null;
        var limits = await seekerLimits.GetAsync(me, ct);
        return ToRoom(r, me, limits.IsPlus, TripFree(limits), DirectFree(limits));
    }

    // ------------------------------------------------------------------ messages page

    private static readonly string MessagesSql = $"""
        SELECT m."Seq", m."SenderId", su2."Name" AS "SenderName", m."Body", m."Masked", m."SystemKind", m."CreatedAt", m."ExpiresAt", m."ClientMessageId"
        FROM "ChatMessages" m
        JOIN "ChatRoomMembers" mm ON mm."RoomId" = m."RoomId" AND mm."UserId" = @me AND mm."LeftAt" IS NULL
        LEFT JOIN "Users" su2 ON su2."Id" = m."SenderId"
        WHERE m."RoomId" = @room AND m."ExpiresAt" > now() AND m."Seq" > mm."ClearedUpToSeq" AND m."Seq" > mm."JoinedSeq"
          AND m."Seq" > @after AND m."Seq" < @before AND {MemberOf("m.\"RoomId\"")}
          AND (m."SenderId" IS NULL OR NOT {BlockedEitherWay("@me", "m.\"SenderId\"")})
        ORDER BY m."Seq" {"{0}"}
        LIMIT @take
        """;


    // Seq holes are legal: an expired message, one hidden by a block and one before the caller's join or clear all leave a gap, and
    // none of them is a loss. HasMore tells whether the page stopped short because of the limit (older messages for the newest
    // page, newer ones for a forward gap fill); a page with HasMore false has reached the end, and the client may move its cursor
    // to LastSeq (the true room head) past an invisible tail. FirstLiveSeq is the first seq the caller can see.
    public async Task<BuddyResult<ChatMessagesPageDto>> MessagesAsync(Guid me, Guid roomId, long? beforeSeq, long? afterSeq, int? limit, CancellationToken ct = default)
    {
        var head = (await db.Database.SqlQueryRaw<HeadRow>(RoomHeadSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(ct)).FirstOrDefault();
        if (head is null) return BuddyResult<ChatMessagesPageDto>.Fail(SocialErrorTypes.RoomNotFound);
        var take = limit is null ? SocialLimits.MessagesPageDefault : Math.Clamp(limit.Value, 1, SocialLimits.MessagesPageMax);
        // afterSeq reads forward (gap fill); otherwise the newest page before beforeSeq.
        var forward = afterSeq != null && beforeSeq == null;
        var sql = string.Format(MessagesSql, forward ? "ASC" : "DESC");
        var rows = await db.Database.SqlQueryRaw<MessageRow>(sql, Uuid("me", me), Uuid("room", roomId),
            Long("after", afterSeq ?? 0), Long("before", beforeSeq ?? long.MaxValue), Int("take", take + 1)).ToListAsync(ct);
        var hasMore = rows.Count > take;
        var items = rows.Take(take).Select(ToMessage).OrderBy(m => m.Seq).ToList();
        return BuddyResult<ChatMessagesPageDto>.Success(new ChatMessagesPageDto
        {
            Items = items,
            LastSeq = head.Seq,
            PeerLastReadSeq = head.Kind == ChatKinds.Trip || head.Status == ChatRoomStatuses.Active ? head.PeerLastReadSeq : null,
            HasMore = hasMore,
            FirstLiveSeq = head.FirstLiveSeq,
            ServerNow = Utc(head.ServerNow),
        });
    }
}
