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

// Contract 2.6, 3.4: 1-to-1 and plan / event chat rooms on the ChatRooms tables. Every statement issued for a user carries the
// membership predicate (MemberOf); the hub methods also carry the live seeker predicate (SeekerSql). One send statement for REST
// and hub: membership, the outing write state (completed chat open 48 h), the sender hold and the owner-only mode are its
// predicates. A trip-room send writes ONE ChatRooms row + the message + the sender's own member row; receivers' unread is
// computed (LastSeq vs LastReadSeq / JoinedSeq / FirstLiveSeq), never written per member.
public sealed class SocialChatService(
    ApplicationDbContext db, ISeekerLimits seekerLimits, INoticeWriter notices, SocialAfterCommit afterCommit,
    TimeProvider clock, ILogger<SocialChatService> logger, ITripGroupChat groupChat, IRateLimitService limiter,
    IDirectTextQuota directQuota) : ISocialChatService
{
    // The caller is a live member of room {room}.
    public static string MemberOf(string room) =>
        $"""EXISTS (SELECT 1 FROM "ChatRoomMembers" mo WHERE mo."RoomId" = {room} AND mo."UserId" = @me AND mo."LeftAt" IS NULL)""";

    // The caller is still an active seeker (role change or pause refuses with the socket still open).
    public static readonly string SeekerSql = $"""EXISTS (SELECT 1 FROM "Users" su WHERE su."Id" = @me AND {ActiveSeeker("su")})""";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // Target's MessagePolicy: Everyone, or Friends = only his friends start a chat.
    public static bool PolicyAllows(string? policy, bool areFriends) => policy switch
    {
        MessagePolicies.Friends => areFriends,
        _ => true,
    };

    // A plan / event room takes no message: the outing is hidden, locked, deleted, or completed more than 48 h ago.
    public static readonly string TripReadOnlySql = $"""
        (r."Kind" = '{ChatKinds.Trip}' AND NOT EXISTS (
           SELECT 1 FROM "Trips" wt WHERE wt."Id" = r."TripId" AND wt."HiddenByAdminAt" IS NULL AND wt."LockedAt" IS NULL
             AND (wt."State" = '{OutingStates.Active}'
                  OR (wt."State" = '{OutingStates.Completed}' AND wt."CompletedAt" > now() - {Interval(OutingLimits.ChatAfterEnd)}))))
        """;

    // The sender is on hold (the one hold column): no send in any room.
    public const string HeldSql = """
        EXISTS (SELECT 1 FROM "Users" hu WHERE hu."Id" = @me AND hu."FriendRequestsHeldUntil" > now())
        """;

    // Unread of one member row (alias mu): computed for trip rooms, stored for direct rooms. A trip-room message of a sender in a
    // block with the member (either way) is hidden from him, so it is not unread either; the count runs only for a member who
    // has any block row.
    private static readonly string UnreadOf = $"""
        (CASE WHEN r."Kind" = '{ChatKinds.Trip}' THEN GREATEST(0, r."LastSeq" - GREATEST(mu."LastReadSeq", mu."JoinedSeq", r."FirstLiveSeq" - 1)
                - (CASE WHEN EXISTS (SELECT 1 FROM "UserBlocks" ua WHERE ua."BlockerId" = mu."UserId")
                              OR EXISTS (SELECT 1 FROM "UserBlocks" ua WHERE ua."BlockedId" = mu."UserId")
                        THEN (SELECT count(*) FROM "ChatMessages" bx
                              WHERE bx."RoomId" = r."Id" AND bx."Seq" > GREATEST(mu."LastReadSeq", mu."JoinedSeq", r."FirstLiveSeq" - 1)
                                AND bx."SenderId" IS NOT NULL AND {BlockedEitherWay("mu.\"UserId\"", "bx.\"SenderId\"")})
                        ELSE 0 END))::int
              ELSE mu."UnreadCount" END)
        """;

    // ------------------------------------------------------------------ unread

    private static readonly string UnreadSql = $"""
        SELECT mu."UserId",
               COALESCE(sum({UnreadOf}) FILTER (WHERE mu."ListBucket" = '{ChatBuckets.People}'), 0)::int AS "People",
               COALESCE(sum({UnreadOf}) FILTER (WHERE mu."ListBucket" = '{ChatBuckets.Trips}'), 0)::int AS "Trips",
               COALESCE(sum({UnreadOf}) FILTER (WHERE mu."ListBucket" = '{ChatBuckets.Requests}'), 0)::int AS "Requests"
        FROM "ChatRoomMembers" mu
        JOIN "ChatRooms" r ON r."Id" = mu."RoomId"
        WHERE mu."UserId" = ANY(@users) AND mu."LeftAt" IS NULL AND (mu."UnreadCount" > 0 OR mu."ListBucket" = '{ChatBuckets.Trips}')
        GROUP BY mu."UserId"
        """;

    public static async Task<Dictionary<Guid, ChatUnreadDto>> UnreadManyAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> users, CancellationToken ct = default)
    {
        if (users.Count == 0) return [];
        var rows = await db.Database.SqlQueryRaw<UnreadRow>(UnreadSql, Uuids("users", users.Distinct().ToArray())).ToListAsync(ct);
        return rows.ToDictionary(r => r.UserId, r => new ChatUnreadDto
        {
            People = r.People, Trips = r.Trips, Requests = r.Requests, Total = r.People + r.Trips + r.Requests,
        });
    }

    public static async Task<ChatUnreadDto> UnreadAsync(ApplicationDbContext db, Guid me, CancellationToken ct = default)
        => (await UnreadManyAsync(db, [me], ct)).GetValueOrDefault(me) ?? new ChatUnreadDto();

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
        SELECT r."Id" AS "RoomId", r."Kind", r."Status", r."RequestedByUserId", r."LastSeq", r."LastPreview", r."LastMessageAt", r."TripId",
               r."BlockedAt", r."OnlyOwnerSends", t."OwnerUserId" AS "TripOwnerId", COALESCE(ou."Name", '') AS "TripOwnerName",
               mm."LastReadSeq", {UnreadOf.Replace("mu.", "mm.")} AS "UnreadCount", mm."SortAt", mm."LeftAt", mm."SentCount", mm."Muted",
               (CASE WHEN r."Kind" = '{ChatKinds.Trip}' THEN COALESCE(r."LastMessageAt", r."CreatedAt") ELSE mm."SortAt" END) AS "ListAt",
               peer."Id" AS "PeerId", COALESCE(peer."Name", '') AS "PeerName",
               (CASE WHEN peer."Id" IS NOT NULL AND {FriendSql.AreFriends("@me", "peer.\"Id\"")} THEN peer."Username" END) AS "PeerUsername",
               EXISTS (SELECT 1 FROM "ChatMessages" lm WHERE lm."RoomId" = r."Id" AND lm."Seq" = r."LastSeq" AND lm."SenderId" IS NOT NULL
                       AND lm."SenderId" <> @me AND {BlockedEitherWay("@me", "lm.\"SenderId\"")}) AS "LastSenderBlocked",
               peer."ProfilePhotoUrl" AS "PeerPhoto", pp."HomeCityName" AS "PeerHomeCity", pp."Gender" AS "PeerGender", pm."LastReadSeq" AS "PeerLastReadSeq",
               (peer."Id" IS NOT NULL AND {FriendSql.AreFriends("@me", "peer.\"Id\"")}) AS "PeerIsFriend",
               t."Title" AS "TripTitle", t."Kind" AS "TripKind", {TripReadOnlySql} AS "ReadOnly",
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
        if (unread) filter += $""" AND mm."LeftAt" IS NULL AND {UnreadOf.Replace("mu.", "mm.")} > 0""";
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
            Unread = await UnreadAsync(db, me, ct),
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

    // The day's free Direct text is used up (never asked for a sender who sends freely): one counter read.
    private async Task<bool> DirectSpentAsync(Guid me, SeekerLimits limits, CancellationToken ct)
        => !DirectFree(limits) && await directQuota.SpentAsync(me, ct);

    private FreeDirectTextDto? FreeTextOf(SeekerLimits limits, bool spent) => DirectFree(limits) ? null : new FreeDirectTextDto
    {
        Limit = SocialLimits.FreeDirectTextsPerDay,
        Used = spent ? SocialLimits.FreeDirectTextsPerDay : 0,
        ResetsAt = directQuota.ResetsAtUtc(),
    };

    private BuddyResult<ChatMessageDto> DirectTextSpent(DateTime resetsAtUtc) => BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.PlusRequired,
        new
        {
            limit = SocialLimits.FreeDirectTextsPerDay, availableAt = resetsAtUtc, serverNow = Utc(Now),
            retryAfterSeconds = RateLimitRetry.Seconds(resetsAtUtc, Utc(Now)),
        });

    private async Task<DirectTextSlot?> TakeDirectAsync(Guid me, Guid clientMessageId, SeekerLimits limits, CancellationToken ct)
        => DirectFree(limits) ? null : await directQuota.TakeAsync(me, clientMessageId, ct);

    // stored: the message is in the room (by this call or by its twin with the same client id).
    private async Task SettleDirectAsync(Guid me, Guid clientMessageId, DirectTextSlot? slot, bool stored)
    {
        if (slot is not { } s) return;
        if (!stored && s.State == DirectTextTake.Taken) await directQuota.ReleaseAsync(me, clientMessageId, s.Day);
        else if (stored && s.State is DirectTextTake.Held or DirectTextTake.Unknown) await directQuota.TakeAsync(me, clientMessageId);
    }

    // The database refused a slot the counter store had granted: texts stored while the store was down go back into it.
    private Task RestoreDirectAsync(Guid me, DirectTextSlot? slot, BuddyResult<ChatMessageDto>? result, CancellationToken ct)
        => slot is { State: DirectTextTake.Taken } && result is { Ok: false, ErrorType: SocialErrorTypes.PlusRequired }
            ? directQuota.RestoreAsync(me, ct)
            : Task.CompletedTask;

    public async Task<ChatRoomDto?> TripRoomAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        var r = (await db.Database.SqlQueryRaw<RoomRow>(RoomSelect + ByTripFilter, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct)).FirstOrDefault();
        if (r is null) return null;
        var limits = await seekerLimits.GetAsync(me, ct);
        return ToRoom(r, me, limits.IsPlus, TripFree(limits), DirectFree(limits));
    }

    // freeText: the day fact of the caller's free Direct text, put on Direct rooms only (the page / room read computes it once).
    internal static ChatRoomDto ToRoom(RoomRow r, Guid me, bool isPlus, bool groupChat = true, bool? directFree = null, bool directSpent = false,
        FreeDirectTextDto? freeText = null)
    {
        var direct = r.Kind == ChatKinds.Direct;
        var iStarted = direct && r.RequestedByUserId == me;
        // A starter never learns of a decline: he keeps seeing his request.
        var status = r.Status == ChatRoomStatuses.Declined ? ChatRoomStatuses.Request : r.Status;
        var trip = r.Kind == ChatKinds.Trip;
        var isOwner = trip && r.TripOwnerId == me;
        var locked = LockOf(r.Kind, r.Status, iStarted, r.LastSeq, r.LeftAt != null, isPlus, groupChat, r.SentCount, directFree,
            ownerOnly: trip && r.OnlyOwnerSends && !isOwner, readOnly: trip && r.ReadOnly, directSpent: directSpent);
        return new ChatRoomDto
        {
            RoomId = r.RoomId,
            Kind = r.Kind,
            Status = status,
            IStarted = iStarted,
            Peer = direct && r.PeerId is { } peerId ? Person(peerId, r.PeerName, r.PeerUsername, r.PeerPhoto, r.PeerHomeCity, r.PeerGender) : null,
            Trip = direct || r.TripId is null ? null : new RoomTripDto
            {
                TripId = r.TripId.Value, Title = r.TripTitle ?? string.Empty, MemberCount = r.MemberCount, CityKey = r.TripCityKey ?? 0,
                PhotoUrls = (r.MemberPhotos ?? []).Select(Face).OfType<string>().ToList(),
                MemberInitials = (r.MemberNames ?? []).Select(SocialRules.Initial).ToList(),
                IsOwner = isOwner,
                OwnerName = SocialRules.FirstName(r.TripOwnerName),
                OnlyOwnerSends = r.OnlyOwnerSends,
                OutingKind = OutingKinds.ToWire(r.TripKind ?? OutingKinds.Plan),
                ReadOnly = r.ReadOnly,
            },
            PeerIsFriend = direct && r.PeerIsFriend,
            Muted = r.Muted,
            LastSeq = r.LastSeq,
            LastReadSeq = r.LastReadSeq,
            PeerLastReadSeq = direct && r.Status == ChatRoomStatuses.Active ? r.PeerLastReadSeq : null,
            Unread = r.LeftAt != null ? 0 : r.UnreadCount,
            LastMessageAt = r.LastMessageAt is { } at ? Utc(at) : null,
            // The last line is from someone in a block with the caller: his messages page hides it, so the list does too.
            Preview = r.LastSenderBlocked ? null : r.LastPreview,
            CanSend = locked == ChatLocks.None,
            Lock = locked,
            FreeText = direct ? freeText : null,
        };
    }

    // left: trip room left, or a Direct room the caller declined (contract 2.6: the decliner cannot message for 30 days; the starter
    // never learns of it). plus, Direct (owner 2026-12-02): a Free sender used the day's free Direct text (directSpent: every Direct
    // room until 00:00 IST), or waits on his own request (Plus sends on). plus, Trip: a member without the SeekerGroupChat switch
    // sent his one message in this room. awaitingReply: a starter of a Direct request after his first message
    // (not Plus), or of a declined one (no leak); it holds even when Plus cannot be bought. directFree (default isPlus) decides
    // only the plus lock: DirectFree(limits). ownerOnly (I-39): a trip member while the owner set "Only me"; it beats plus.
    // readOnly: the outing takes no messages (hidden, locked, completed past 48 h); it beats every lock but left.
    public static string LockOf(string kind, string status, bool iStarted, long lastSeq, bool left, bool isPlus, bool groupChat = true, int sentCount = 0,
        bool? directFree = null, bool ownerOnly = false, bool readOnly = false, bool directSpent = false)
    {
        if (left) return ChatLocks.Left;
        if (readOnly) return OutingChatLocks.ReadOnly;
        if (kind == ChatKinds.Direct && status == ChatRoomStatuses.Declined && !iStarted) return ChatLocks.Left;
        if (ownerOnly) return ChatLocks.OwnerOnly;
        if (kind == ChatKinds.Direct)
        {
            var waitsOnRequest = iStarted && lastSeq >= 1 && status is ChatRoomStatuses.Request or ChatRoomStatuses.Declined;
            if (!(directFree ?? isPlus) && (directSpent || waitsOnRequest)) return ChatLocks.Plus;
        }
        else if (!SendsFreely(kind, isPlus, groupChat) && sentCount >= SocialLimits.FreeMessagesPerRoom) return ChatLocks.Plus;
        if (kind == ChatKinds.Direct && iStarted && lastSeq >= 1
            && (status == ChatRoomStatuses.Declined || (status == ChatRoomStatuses.Request && !isPlus)))
            return ChatLocks.AwaitingReply;
        return ChatLocks.None;
    }

    // Plus sends freely: a Direct room by the plan, a trip group room by the SeekerGroupChat switch. Everyone else: one Direct
    // text per IST day (IDirectTextQuota), one message per trip room.
    public static bool SendsFreely(string kind, bool isPlus, bool groupChat) => kind == ChatKinds.Trip ? groupChat : isPlus;

    // Direct rooms send freely on Plus, and also when Plus cannot be bought (payment off or no plan), so the lock is never a dead end.
    public static bool DirectFree(SeekerLimits limits) => limits.IsPlus || !limits.CanUpgrade;

    // Trip group rooms the same way: the SeekerGroupChat switch, or Plus cannot be bought.
    public static bool TripFree(SeekerLimits limits) => limits.GroupChat || !limits.CanUpgrade;

    // ------------------------------------------------------------------ start (POST /chat/rooms) and preflight

    private static readonly string PairSql = $"""
        SELECT t."Id" AS "TargetId", COALESCE(t."Name", '') AS "TargetName",
               (CASE WHEN {FriendSql.AreFriends("@me", "@him")} THEN t."Username" END) AS "TargetUsername",
               t."ProfilePhotoUrl" AS "TargetPhoto", tp."HomeCityName" AS "TargetHomeCity", tp."Gender" AS "TargetGender", tp."MessagePolicy", tp."NotifyMessages",
               {FriendSql.AreFriends("@me", "@him")} AS "AreFriends",
               EXISTS (SELECT 1 FROM "Trips" tr WHERE tr."State" = '{OutingStates.Active}'
                       AND (tr."OwnerUserId" = @me OR EXISTS (SELECT 1 FROM "TripMembers" m1 WHERE m1."TripId" = tr."Id" AND m1."UserId" = @me AND m1."Status" = '{TripMemberStatuses.Joined}'))
                       AND (tr."OwnerUserId" = @him OR EXISTS (SELECT 1 FROM "TripMembers" m2 WHERE m2."TripId" = tr."Id" AND m2."UserId" = @him AND m2."Status" = '{TripMemberStatuses.Joined}'))) AS "SharedTrip",
               {JoinBlocks("@me", "@him")} AS "JoinBlocks",
               r."Id" AS "RoomId", r."Status" AS "RoomStatus", r."RequestedByUserId" AS "RoomStarter",
               (SELECT count(*) FROM "ChatRooms" c WHERE c."RequestedByUserId" = @me AND c."ChargedAt" >= @since)::int AS "Charged"
        FROM "Users" t
        JOIN "UserProfiles" tp ON tp."UserId" = t."Id"
        LEFT JOIN "ChatRooms" r ON r."Kind" = '{ChatKinds.Direct}' AND r."PairLowId" = LEAST(@me, @him) AND r."PairHighId" = GREATEST(@me, @him)
          AND {MemberOf("r.\"Id\"")}
        WHERE t."Id" = @him AND {ActiveSeeker("t")} AND NOT {BlockedEitherWay("@me", "@him")}
        """;

    private async Task<PairRow?> PairAsync(Guid me, Guid him, CancellationToken ct)
        => me == him ? null : (await db.Database.SqlQueryRaw<PairRow>(PairSql, Uuid("me", me), Uuid("him", him),
            At("since", Now - NewChatWindow)).ToListAsync(ct)).FirstOrDefault();

    // New chats with non-friends are counted over a rolling 24 h (SeekerNewChatsPerDay), never by calendar month.
    public static readonly TimeSpan NewChatWindow = TimeSpan.FromHours(24);

    // NewChatLimit data: the oldest chat charged in the window frees its slot 24 h after it was charged.
    public static object NewChatLimitData(int limit, int used, bool canUpgrade, DateTime? oldestChargedUtc, DateTime nowUtc) => new
    {
        limit,
        used,
        canUpgrade,
        availableAt = (oldestChargedUtc is { } oldest ? Utc(oldest) : nowUtc) + NewChatWindow,
        serverNow = nowUtc,
        retryAfterSeconds = RateLimitRetry.Seconds((oldestChargedUtc is { } first ? Utc(first) : nowUtc) + NewChatWindow, nowUtc),
    };

    // Free chat (no charge, no request box): a friend, or a co-member of an active outing.
    private static bool IsFree(PairRow p) => p.AreFriends || p.SharedTrip;

    private static bool CanMessage(PairRow p) => PolicyAllows(p.MessagePolicy, p.AreFriends) && !p.JoinBlocks;

    // The decliner of a Direct request (contract 2.6): 403 CannotMessage, no room shown. The starter keeps his request view.
    private static bool IDeclined(PairRow p, Guid me) => p.RoomId != null && p.RoomStatus == ChatRoomStatuses.Declined && p.RoomStarter != me;

    public async Task<BuddyResult<ChatPreflightDto>> WithUserAsync(Guid me, Guid him, CancellationToken ct = default)
    {
        var p = await PairAsync(me, him, ct);
        if (p is null) return BuddyResult<ChatPreflightDto>.Fail(SocialErrorTypes.PersonNotFound);
        var limits = await seekerLimits.GetAsync(me, ct);
        var spent = await DirectSpentAsync(me, limits, ct);
        var declined = IDeclined(p, me);
        var room = !declined && p.RoomId is { } roomId ? await RoomAsync(me, roomId, limits, spent, ct) : null;
        var free = IsFree(p);
        var canMessage = !declined && (room != null || CanMessage(p));
        var locked = room?.Lock ?? (spent ? ChatLocks.Plus : !free && p.Charged >= limits.NewChatsPerDay ? ChatLocks.Limit : ChatLocks.None);
        return BuddyResult<ChatPreflightDto>.Success(new ChatPreflightDto
        {
            Room = room,
            Peer = Person(p.TargetId, p.TargetName, p.TargetUsername, p.TargetPhoto, p.TargetHomeCity, p.TargetGender),
            CanMessage = canMessage,
            Lock = locked,
            NewChats = new LimitUseDto { Limit = limits.NewChatsPerDay, Used = p.Charged },
            IsFree = free,
            FreeText = FreeTextOf(limits, spent),
        });
    }

    private static readonly string InsertRoomSql = $"""
        INSERT INTO "ChatRooms" ("Id", "Kind", "PairLowId", "PairHighId", "Status", "RequestedByUserId", "ChargedAt", "LastSeq", "CreatedAt")
        VALUES (gen_random_uuid(), '{ChatKinds.Direct}', LEAST(@me, @him), GREATEST(@me, @him), @status, @me, @charged, 0, now())
        ON CONFLICT ("PairLowId", "PairHighId") WHERE "Kind" = '{ChatKinds.Direct}' DO NOTHING
        RETURNING "Id" AS "Value"
        """;

    private static readonly string InsertPairMembersSql = $"""
        INSERT INTO "ChatRoomMembers" ("RoomId", "UserId", "LastReadSeq", "UnreadCount", "ListBucket", "ClearedUpToSeq", "JoinedSeq", "SortAt")
        SELECT @room, x.uid, 0, 0, x.bucket, 0, 0, now()
        FROM (VALUES (@me, '{ChatBuckets.People}'), (@him, @hisBucket)) AS x(uid, bucket)
        WHERE EXISTS (SELECT 1 FROM "ChatRooms" r WHERE r."Id" = @room AND r."RequestedByUserId" = @me)
        ON CONFLICT DO NOTHING
        """;

    public async Task<BuddyResult<StartedChatDto>> StartAsync(Guid me, Guid him, Guid clientMessageId, string text, CancellationToken ct = default)
    {
        var clean = CleanText(text);
        if (clean is null) return BuddyResult<StartedChatDto>.Fail(SocialErrorTypes.TextTooLong);
        if (!await GuidelinesAcceptedAsync(db, me, ct)) return BuddyResult<StartedChatDto>.Fail(SocialErrorTypes.GuidelinesNotAccepted);
        var p = await PairAsync(me, him, ct);
        if (p is null) return BuddyResult<StartedChatDto>.Fail(SocialErrorTypes.PersonNotFound);
        if (IDeclined(p, me)) return BuddyResult<StartedChatDto>.Fail(SocialErrorTypes.CannotMessage);
        if (p.RoomId is { } existing) return await SendAsStartAsync(me, existing, clientMessageId, clean, ct);
        if (!CanMessage(p)) return BuddyResult<StartedChatDto>.Fail(SocialErrorTypes.CannotMessage);

        var free = IsFree(p);
        var limits = await seekerLimits.GetAsync(me, ct);
        var myName = await MyNameAsync(me, ct);
        var slot = await TakeDirectAsync(me, clientMessageId, limits, ct);
        if (slot is { State: DirectTextTake.Spent } gone)
        {
            var spentNow = DirectTextSpent(gone.ResetsAtUtc);
            return BuddyResult<StartedChatDto>.Fail(spentNow.ErrorType!, spentNow.ErrorData);
        }
        (Guid? Room, BuddyResult<ChatMessageDto>? Error) outcome;
        try
        {
            outcome = await StartInTxAsync(me, him, clientMessageId, clean, myName, free, limits, slot, ct);
        }
        catch
        {
            await SettleDirectAsync(me, clientMessageId, slot, stored: false);
            throw;
        }
        await SettleDirectAsync(me, clientMessageId, slot, stored: outcome.Error is { Ok: true });
        await RestoreDirectAsync(me, slot, outcome.Error, ct);

        // Lost the pair race: the room exists now, so this is a send.
        if (outcome.Room is null && outcome.Error is null)
        {
            var again = await PairAsync(me, him, ct);
            return again?.RoomId is { } raced
                ? await SendAsStartAsync(me, raced, clientMessageId, clean, ct)
                : BuddyResult<StartedChatDto>.Fail(SocialErrorTypes.PersonNotFound);
        }
        if (outcome.Error is { Ok: false } failed) return BuddyResult<StartedChatDto>.Fail(failed.ErrorType!, failed.ErrorData);
        await afterCommit.FlushAsync(ct);
        var room = await RoomAsync(me, outcome.Room!.Value, ct);
        return BuddyResult<StartedChatDto>.Success(new StartedChatDto { Room = room!, Message = outcome.Error!.Value! });
    }

    private Task<(Guid? Room, BuddyResult<ChatMessageDto>? Error)> StartInTxAsync(Guid me, Guid him, Guid clientMessageId, string clean,
        string myName, bool free, SeekerLimits limits, DirectTextSlot? slot, CancellationToken ct)
        => LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockSenderAsync(db, me, c);
            await BuddyLocks.LockPairAsync(db, me, him, c);
            if (slot is { State: DirectTextTake.Unknown or DirectTextTake.Taken } open && await directQuota.SpentInDbAsync(me, clientMessageId, c))
                return (Room: (Guid?)null, Error: (BuddyResult<ChatMessageDto>?)DirectTextSpent(open.ResetsAtUtc));
            if (!free)
            {
                var used = (await db.Database.SqlQueryRaw<ChargedRow>(ChargedSql, Uuid("me", me), At("since", Now - NewChatWindow)).ToListAsync(c)).First();
                if (used.Used >= limits.NewChatsPerDay)
                    return (Room: (Guid?)null, Error: (BuddyResult<ChatMessageDto>?)BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.NewChatLimit,
                        NewChatLimitData(limits.NewChatsPerDay, used.Used, limits.CanUpgrade, used.Oldest, Now)));
            }
            var status = free ? ChatRoomStatuses.Active : ChatRoomStatuses.Request;
            var roomId = (await db.Database.SqlQueryRaw<Guid>(InsertRoomSql, Uuid("me", me), Uuid("him", him), Text("status", status),
                new NpgsqlParameter("charged", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = free ? DBNull.Value : (object)Utc(Now) }).ToListAsync(c)).FirstOrDefault();
            if (roomId == Guid.Empty) return (Room: (Guid?)null, Error: (BuddyResult<ChatMessageDto>?)null);
            await db.Database.ExecuteSqlRawAsync(InsertPairMembersSql,
                [Uuid("room", roomId), Uuid("me", me), Uuid("him", him), Text("hisBucket", free ? ChatBuckets.People : ChatBuckets.Requests)], c);
            var sent = await SendInTxAsync(me, roomId, clientMessageId, clean, myName, limits.IsPlus, DirectFree(limits), TripFree(limits), c);
            if (!sent.Ok) return (Room: (Guid?)roomId, Error: (BuddyResult<ChatMessageDto>?)sent);
            await tx.CommitAsync(c);
            return (Room: (Guid?)roomId, Error: (BuddyResult<ChatMessageDto>?)sent);
        }, ct, logger), (Room: (Guid?)null, Error: (BuddyResult<ChatMessageDto>?)BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.TooManyRequests)));

    // Under the sender lock: the chats charged in the rolling window and the oldest of them.
    private const string ChargedSql = """
        SELECT count(*)::int AS "Used", min(c."ChargedAt") AS "Oldest" FROM "ChatRooms" c WHERE c."RequestedByUserId" = @me AND c."ChargedAt" >= @since
        """;

    private async Task<BuddyResult<StartedChatDto>> SendAsStartAsync(Guid me, Guid roomId, Guid clientMessageId, string text, CancellationToken ct)
    {
        var sent = await SendCoreAsync(me, roomId, clientMessageId, text, ct);
        if (!sent.Ok) return BuddyResult<StartedChatDto>.Fail(sent.ErrorType!, sent.ErrorData);
        var room = await RoomAsync(me, roomId, ct);
        return room is null
            ? BuddyResult<StartedChatDto>.Fail(SocialErrorTypes.RoomNotFound)
            : BuddyResult<StartedChatDto>.Success(new StartedChatDto { Room = room, Message = sent.Value!, IntoExistingRoom = true });
    }

    // ------------------------------------------------------------------ send / read

    private static string? CleanText(string? text)
    {
        var t = ContactMask.StripInvisible(text ?? string.Empty).Trim();
        return t.Length is 0 or > SocialLimits.ChatTextMax ? null : t;
    }

    private async Task<string> MyNameAsync(Guid me, CancellationToken ct)
        => await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? string.Empty;

    private static readonly string ReplaySql = $"""
        SELECT m."Seq", m."SenderId", su2."Name" AS "SenderName", m."Body", m."Masked", m."SystemKind", m."CreatedAt", m."ExpiresAt", m."ClientMessageId"
        FROM "ChatMessages" m LEFT JOIN "Users" su2 ON su2."Id" = m."SenderId"
        WHERE m."RoomId" = @room AND m."SenderId" = @me AND m."ClientMessageId" = @client AND {MemberOf("m.\"RoomId\"")}
        """;

    // I-39: a trip room set to "Only me" takes sends from its owner only.
    internal static readonly string OwnerOnlySql = $"""
        (r."Kind" = '{ChatKinds.Trip}' AND r."OnlyOwnerSends"
         AND NOT EXISTS (SELECT 1 FROM "Trips" ot WHERE ot."Id" = r."TripId" AND ot."OwnerUserId" = @me))
        """;

    internal static readonly string BumpSql = $"""
        WITH old AS (SELECT r0."Status" FROM "ChatRooms" r0 WHERE r0."Id" = @room)
        UPDATE "ChatRooms" r SET "LastSeq" = r."LastSeq" + 1, "LastMessageAt" = now(), "LastPreview" = @preview,
               "Status" = CASE WHEN r."Status" = '{ChatRoomStatuses.Request}' AND r."RequestedByUserId" <> @me THEN '{ChatRoomStatuses.Active}' ELSE r."Status" END
        WHERE r."Id" = @room AND {MemberOf("r.\"Id\"")} AND {SeekerSql}
          AND NOT (r."Status" = '{ChatRoomStatuses.Request}' AND r."RequestedByUserId" = @me AND r."LastSeq" >= 1 AND NOT @plus)
          AND r."Status" <> '{ChatRoomStatuses.Declined}'
          AND NOT {OwnerOnlySql}
          AND NOT {TripReadOnlySql}
          AND NOT {HeldSql}
        RETURNING r."LastSeq" AS "Seq", r."Status", r."Kind", r."BlockedAt", (SELECT old."Status" FROM old) AS "OldStatus"
        """;

    // The room as its member sees it before and after a send: kind, outing kind, and why a send would be refused.
    internal static readonly string StateSql = $"""
        SELECT r."Status", r."RequestedByUserId", r."LastSeq", r."Kind", {OwnerOnlySql} AS "OwnerOnlyBlocks",
               {TripReadOnlySql} AS "ReadOnly", {HeldSql} AS "Held",
               (SELECT su."FriendRequestsHeldUntil" FROM "Users" su WHERE su."Id" = @me) AS "HeldUntil", now() AS "Now",
               t."Kind" AS "TripKind", t."HiddenByAdminAt" AS "TripHiddenAt", t."State" AS "TripState"
        FROM "ChatRooms" r LEFT JOIN "Trips" t ON t."Id" = r."TripId"
        WHERE r."Id" = @room AND {MemberOf("r.\"Id\"")}
        """;

    // Under the room row lock taken by BumpSql. No row = a member without the group switch already sent his one message in this
    // trip room (a Direct send always counts: its gate is the day's free text). The sender's own read mark moves with his
    // message (his row is the only member row a trip send writes).
    private static readonly string CountSendSql = $"""
        WITH old AS (SELECT o."LastReadSeq" FROM "ChatRoomMembers" o WHERE o."RoomId" = @room AND o."UserId" = @me)
        UPDATE "ChatRoomMembers" m SET "SentCount" = m."SentCount" + 1, "LastReadSeq" = GREATEST(m."LastReadSeq", @seq)
        WHERE m."RoomId" = @room AND m."UserId" = @me AND m."LeftAt" IS NULL AND (@unlimited OR m."SentCount" < {SocialLimits.FreeMessagesPerRoom})
        RETURNING m."SentCount" AS "SentCount", (SELECT old."LastReadSeq" FROM old) AS "ReadBefore"
        """;

    // Group ticks: every live member of a trip room with the lowest read mark among them. A sender's own send lifts his mark
    // past his message, so this one value serves every viewer.
    private static readonly string TripReadFloorSql = $"""
        SELECT m."UserId", min(m."LastReadSeq") OVER () AS "Floor"
        FROM "ChatRoomMembers" m
        WHERE m."RoomId" = @room AND m."LeftAt" IS NULL AND {MemberOf("m.\"RoomId\"")}
        """;

    // Trip rooms: ONE read of the receivers, no member write. A member in a block with the sender (either way) gets no event and
    // no push; a muted member gets the event but no push. NotifyMessages does not silence a trip room (P9): only Muted does.
    private static readonly string TripReceiversSql = $"""
        SELECT m."UserId", (m."UserId" <> @me AND NOT m."Muted") AS "Push"
        FROM "ChatRoomMembers" m
        WHERE m."RoomId" = @room AND m."LeftAt" IS NULL AND NOT {BlockedEitherWay("@me", "m.\"UserId\"")} AND {MemberOf("@room")}
        """;

    private static readonly string InsertMessageSql = $"""
        INSERT INTO "ChatMessages" ("RoomId", "Seq", "SenderId", "ClientMessageId", "Body", "Masked", "CreatedAt", "ExpiresAt")
        SELECT @room, @seq, @me, @client, @body, @masked, now(), now() + make_interval(secs => @life)
        WHERE {MemberOf("@room")}
        ON CONFLICT ("RoomId", "SenderId", "ClientMessageId") WHERE "ClientMessageId" IS NOT NULL DO NOTHING
        RETURNING "CreatedAt", "ExpiresAt"
        """;

    // A reply (or a decline) brings the waiting first message back to the normal 24 hour life.
    private static readonly string ShortenSql = $"""
        UPDATE "ChatMessages" m SET "ExpiresAt" = now() + {Interval(SocialLimits.MessageLife)}
        WHERE m."RoomId" = @room AND m."ExpiresAt" > now() + {Interval(SocialLimits.MessageLife)} AND {MemberOf("m.\"RoomId\"")}
        """;

    private static readonly string FanOutSql = $"""
        UPDATE "ChatRoomMembers" m SET "SortAt" = now(),
               "UnreadCount" = m."UnreadCount" + CASE WHEN m."UserId" <> @me THEN 1 ELSE 0 END,
               "LastReadSeq" = CASE WHEN m."UserId" = @me THEN @seq ELSE m."LastReadSeq" END,
               "ListBucket" = CASE WHEN m."ListBucket" = '{ChatBuckets.Hidden}' OR (m."ListBucket" = '{ChatBuckets.Requests}' AND @activated)
                                   THEN @bucket ELSE m."ListBucket" END
        WHERE m."RoomId" = @room AND m."LeftAt" IS NULL AND {MemberOf("@room")}
        RETURNING m."UserId" AS "Value"
        """;

    // Direct rooms: the receiver's NotifyMessages switch and his per-room mute (in the receiver statement).
    private static readonly string NotifySql = $"""
        SELECT p."UserId" AS "Value" FROM "UserProfiles" p
        JOIN "ChatRoomMembers" cm ON cm."RoomId" = @room AND cm."UserId" = p."UserId" AND NOT cm."Muted"
        WHERE p."UserId" = ANY(@users) AND p."NotifyMessages" AND {MemberOf("@room")}
        """;

    // Spec 25: every send (first message, a receiver's reply, a trip group line) needs the accepted guidelines, checked before
    // any limit is charged and before anything is stored.
    public async Task<BuddyResult<ChatMessageDto>> SendAsync(Guid me, Guid roomId, Guid clientMessageId, string text, CancellationToken ct = default)
    {
        if (CleanText(text) is null) return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.TextTooLong);
        if (!await GuidelinesAcceptedAsync(db, me, ct)) return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.GuidelinesNotAccepted);
        return await SendCoreAsync(me, roomId, clientMessageId, text, ct);
    }

    private async Task<BuddyResult<ChatMessageDto>> SendCoreAsync(Guid me, Guid roomId, Guid clientMessageId, string text, CancellationToken ct)
    {
        var clean = CleanText(text);
        if (clean is null) return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.TextTooLong);
        var replay = await ReplayAsync(me, roomId, clientMessageId, ct);
        if (replay != null) return BuddyResult<ChatMessageDto>.Success(replay);
        // Trip rooms: the flood gates (per sender, per room) before any transaction; no network call inside it.
        var pre = (await db.Database.SqlQueryRaw<StateRow>(StateSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(ct)).FirstOrDefault();
        if (pre is null) return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.RoomNotFound);
        if (Refusal(pre) is { } refused) return BuddyResult<ChatMessageDto>.Fail(refused, RefusalData(refused, pre));
        if (pre.Kind == ChatKinds.Trip)
        {
            var flood = OutingRateLimits.TripRoomFlood(roomId);
            foreach (var gate in new[] { OutingRateLimits.TripRoomSend(me, roomId), flood }) // batch-loop: two gates
            {
                var taken = await limiter.CheckAsync(gate.Key, gate.Max, gate.Window);
                if (taken.IsAllowed) continue;
                var data = gate.Key == flood.Key && taken.RetryAfter is { } wait
                    ? new { scope = "room", retryAfterSeconds = RateLimitRetry.Seconds(wait) }
                    : RateLimitRetry.Data(taken.RetryAfter, gate.Window);
                return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.TooManyRequests, data);
            }
        }
        var limits = await seekerLimits.GetAsync(me, ct);
        var myName = await MyNameAsync(me, ct);
        var slot = pre.Kind == ChatKinds.Direct ? await TakeDirectAsync(me, clientMessageId, limits, ct) : null;
        _senderCaughtUp = null;
        if (slot is { State: DirectTextTake.Spent } gone) return DirectTextSpent(gone.ResetsAtUtc);
        BuddyResult<ChatMessageDto> result;
        try
        {
            result = await PgRetry.OnceAsync(db, async c =>
            {
                afterCommit.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(c);
                await LockTimeout.SetAsync(db, c);
                if (slot is { State: DirectTextTake.Unknown or DirectTextTake.Taken } open)
                {
                    await BuddyLocks.LockSenderAsync(db, me, c);
                    if (await directQuota.SpentInDbAsync(me, clientMessageId, c)) return DirectTextSpent(open.ResetsAtUtc);
                }
                var sent = await SendInTxAsync(me, roomId, clientMessageId, clean, myName, limits.IsPlus, DirectFree(limits), TripFree(limits), c);
                if (sent.Ok) await tx.CommitAsync(c);
                return sent;
            }, ct, logger);
        }
        catch
        {
            await SettleDirectAsync(me, clientMessageId, slot, stored: false);
            throw;
        }
        await SettleDirectAsync(me, clientMessageId, slot, stored: result.Ok || result.ErrorType == ReplayMarker);
        await RestoreDirectAsync(me, slot, result, ct);
        if (result.Ok)
        {
            await afterCommit.FlushAsync(ct);
            if (_senderCaughtUp is { } caughtUp) await TellSenderCaughtUpAsync(me, roomId, caughtUp, ct);
            return result;
        }
        // A parallel send with the same client id won: answer with the stored message.
        if (result.ErrorType == ReplayMarker)
            return await ReplayAsync(me, roomId, clientMessageId, ct) is { } stored
                ? BuddyResult<ChatMessageDto>.Success(stored)
                : BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.RoomNotFound);
        return result;
    }

    private const string ReplayMarker = "__replay";

    // The sender's read mark before a trip send that also caught him up on others' messages; null = nothing to tell.
    private long? _senderCaughtUp;

    // After the commit, so a read committed in parallel is seen. The message is stored: a failure here only delays a tick.
    private async Task TellSenderCaughtUpAsync(Guid me, Guid roomId, long readBefore, CancellationToken ct)
    {
        try
        {
            await AddTripReadAsync(me, roomId, readBefore, ct);
            await afterCommit.FlushAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Group read hint failed for room {RoomId}", roomId);
        }
    }

    // One DmRead to the other members, only when the room's lowest read mark moved past this member's old mark.
    private async Task AddTripReadAsync(Guid reader, Guid roomId, long readBefore, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<FloorRow>(TripReadFloorSql, Uuid("me", reader), Uuid("room", roomId)).ToListAsync(ct);
        if (rows.Count == 0 || rows[0].Floor <= readBefore) return;
        var payload = new { roomId, userId = reader, seq = rows[0].Floor };
        afterCommit.AddRange(rows.Where(x => x.UserId != reader).Select(x => new SocialHubEvent(x.UserId, SocialHubEventNames.DmRead, payload)));
    }

    private static object? RefusalData(string type, StateRow s)
        => type == SocialErrorTypes.SocialOnHold && s.HeldUntil is { } until
            ? new { until = DateTime.SpecifyKind(until, DateTimeKind.Utc), retryAfterSeconds = RateLimitRetry.Seconds(until, s.Now) }
            : null;

    // Why a send into this room is refused before the statement runs (the statement itself re-checks every one of them).
    private static string? Refusal(StateRow s)
    {
        if (s.Held) return SocialErrorTypes.SocialOnHold;
        if (s.Kind != ChatKinds.Trip || !s.ReadOnly) return null;
        if (s.TripHiddenAt is not null) return SocialErrorTypes.OutingHidden;
        if (s.TripState is OutingStates.Completed or OutingStates.Deleted) return SocialErrorTypes.TripCompleted;
        return SocialErrorTypes.OutingReadOnly;
    }

    private async Task<ChatMessageDto?> ReplayAsync(Guid me, Guid roomId, Guid clientMessageId, CancellationToken ct)
    {
        var r = (await db.Database.SqlQueryRaw<MessageRow>(ReplaySql, Uuid("me", me), Uuid("room", roomId), Uuid("client", clientMessageId))
            .ToListAsync(ct)).FirstOrDefault();
        return r is null ? null : ToMessage(r);
    }

    // Inside the caller's transaction. Hub events, unread counts and the wake go to SocialAfterCommit. isPlus = the real plan (the
    // one-message-until-reply Request rule); directFree / groupChat = sends freely (DirectFree / TripFree).
    private async Task<BuddyResult<ChatMessageDto>> SendInTxAsync(
        Guid me, Guid roomId, Guid clientMessageId, string clean, string myName, bool isPlus, bool directFree, bool groupChat, CancellationToken c)
    {
        var (body, masked) = ContactMask.Apply(clean);
        if (body.Length > SocialLimits.ChatTextMax) body = body[..SocialLimits.ChatTextMax];
        var kind = (await db.Database.SqlQueryRaw<StateRow>(StateSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(c)).FirstOrDefault();
        if (kind is null) return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.RoomNotFound);
        var direct = kind.Kind == ChatKinds.Direct;
        var unlimited = SendsFreely(kind.Kind, directFree, groupChat);
        var preview = SocialRules.Preview(body, kind.Kind == ChatKinds.Trip ? SocialRules.FirstName(myName) : null);

        var bumped = (await db.Database.SqlQueryRaw<BumpRow>(BumpSql, Uuid("me", me), Uuid("room", roomId), Text("preview", preview), Bool("plus", isPlus))
            .ToListAsync(c)).FirstOrDefault();
        if (bumped is null)
        {
            // One re-read tells the cases apart: not a member (or no longer a seeker) vs a starter waiting for a reply.
            var state = (await db.Database.SqlQueryRaw<StateRow>(StateSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(c)).FirstOrDefault();
            if (state is not null && Refusal(state) is { } refused) return BuddyResult<ChatMessageDto>.Fail(refused, RefusalData(refused, state));
            if (state is { OwnerOnlyBlocks: true }) return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.OnlyOwnerSends);
            if (state is null || state.RequestedByUserId != me || state.Status is not (ChatRoomStatuses.Request or ChatRoomStatuses.Declined))
                return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.RoomNotFound);
            return BuddyResult<ChatMessageDto>.Fail(unlimited ? SocialErrorTypes.AwaitingReply : SocialErrorTypes.PlusRequired);
        }
        // A trip room without the group switch takes one message per member; nothing is stored past it (the transaction rolls back).
        var counted = (await db.Database.SqlQueryRaw<CountRow>(CountSendSql, Uuid("me", me), Uuid("room", roomId), Bool("unlimited", direct || unlimited),
            Long("seq", bumped.Seq)).ToListAsync(c)).FirstOrDefault();
        if (counted is null) return BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.PlusRequired);
        var sentCount = counted.SentCount;

        var activated = bumped.OldStatus == ChatRoomStatuses.Request && bumped.Status == ChatRoomStatuses.Active;
        var life = bumped.Status == ChatRoomStatuses.Request ? SocialLimits.RequestFirstMessageLife : SocialLimits.MessageLife;
        var inserted = (await db.Database.SqlQueryRaw<InsertedRow>(InsertMessageSql,
            Uuid("room", roomId), Long("seq", bumped.Seq), Uuid("me", me), Uuid("client", clientMessageId), Text("body", body),
            Bool("masked", masked), Double("life", life.TotalSeconds)).ToListAsync(c)).FirstOrDefault();
        if (inserted is null) return BuddyResult<ChatMessageDto>.Fail(ReplayMarker);
        if (activated) await db.Database.ExecuteSqlRawAsync(ShortenSql, [Uuid("me", me), Uuid("room", roomId)], c);

        var message = new ChatMessageDto
        {
            Seq = bumped.Seq, SenderId = me, SenderName = SocialRules.BubbleName(myName), Text = body, Masked = masked,
            CreatedAt = Utc(inserted.CreatedAt), ExpiresAt = Utc(inserted.ExpiresAt), ClientMessageId = clientMessageId,
        };
        // A send into a blocked room is stored and acked only: no member row, no event, no push.
        if (bumped.BlockedAt != null) return BuddyResult<ChatMessageDto>.Success(message);
        // Direct: this send was the day's free text (FreeDirectTextsPerDay = 1), so every Direct room of the sender is locked now.
        var myLock = direct
            ? directFree ? ChatLocks.None : ChatLocks.Plus
            : !unlimited && sentCount >= SocialLimits.FreeMessagesPerRoom ? ChatLocks.Plus : ChatLocks.None;

        if (bumped.Kind == ChatKinds.Trip)
        {
            if (counted.ReadBefore < bumped.Seq - 1) _senderCaughtUp = counted.ReadBefore;
            var receivers = await db.Database.SqlQueryRaw<ReceiverRow>(TripReceiversSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(c);
            var now = Now;
            var pushes = receivers.Where(r => r.Push)
                .Select(r => OutingPushCopy.ChatMessage(r.UserId, roomId, kind.TripKind ?? OutingKinds.Plan, now)).ToList();
            if (pushes.Count > 0)
            {
                await notices.PushAsync(pushes, c);
                afterCommit.Wake();
            }
            // One payload object for every receiver: the hub flush sends it in ONE Groups call.
            var payload = new { roomId, kind = bumped.Kind, roomStatus = bumped.Status, message };
            afterCommit.AddRange(receivers.Select(r => new SocialHubEvent(r.UserId, SocialHubEventNames.DmMessage, payload)));
            if (myLock == ChatLocks.Plus)
                afterCommit.Add(new SocialHubEvent(me, SocialHubEventNames.DmRoomChanged, new { roomId, status = bumped.Status, @lock = myLock }));
            return BuddyResult<ChatMessageDto>.Success(message);
        }

        var members = await db.Database.SqlQueryRaw<Guid>(FanOutSql,
            Uuid("me", me), Uuid("room", roomId), Long("seq", bumped.Seq), Bool("activated", activated),
            Text("bucket", bumped.Kind == ChatKinds.Trip ? ChatBuckets.Trips : ChatBuckets.People)).ToListAsync(c);
        var others = members.Where(u => u != me).ToList();
        if (others.Count > 0)
        {
            var notify = await db.Database.SqlQueryRaw<Guid>(NotifySql, Uuid("me", me), Uuids("users", others), Uuid("room", roomId)).ToListAsync(c);
            var now = Now;
            var pushes = notify.Select(u => SocialPushCopy.DirectMessage(u, roomId, myName, now)).ToList();
            if (pushes.Count > 0)
            {
                await notices.PushAsync(pushes, c);
                afterCommit.Wake();
            }
        }
        var roomStatus = bumped.Status;
        var directPayload = new { roomId, kind = bumped.Kind, roomStatus, message };
        afterCommit.AddRange(members.Select(u => new SocialHubEvent(u, SocialHubEventNames.DmMessage, directPayload)));
        if (activated)
        {
            // A reply unlocks a Free starter only while his day's free text is unused.
            foreach (var u in members)
            {
                var uLock = u == me ? myLock
                    : DirectFree(await seekerLimits.GetAsync(u, c)) || !await directQuota.SpentInDbAsync(u, null, c) ? ChatLocks.None : ChatLocks.Plus; // batch-loop: a Direct room has 2 members
                afterCommit.Add(new SocialHubEvent(u, SocialHubEventNames.DmRoomChanged, new { roomId, status = roomStatus, @lock = uLock }));
            }
        }
        else if (myLock == ChatLocks.Plus)
            afterCommit.Add(new SocialHubEvent(me, SocialHubEventNames.DmRoomChanged, new { roomId, status = roomStatus, @lock = myLock }));
        afterCommit.UnreadFor(others);
        return BuddyResult<ChatMessageDto>.Success(message);
    }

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
        // A Request room never tells the starter it was read.
        if (r.Kind == ChatKinds.Direct && r.Status == ChatRoomStatuses.Active && r.PeerId is { } peer && r.BlockedAt is null)
            afterCommit.Add(new SocialHubEvent(peer, SocialHubEventNames.DmRead, new { roomId, userId = me, seq = r.Seq }));
        if (r.Kind == ChatKinds.Trip && r.Seq > r.ReadBefore) await AddTripReadAsync(me, roomId, r.ReadBefore, ct);
        afterCommit.UnreadFor([me]);
        await afterCommit.FlushAsync(ct);
        return BuddyResult<ChatUnreadDto>.Success(await UnreadAsync(db, me, ct));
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

    // Trip rooms: the lowest read mark of the OTHER live members (null = nobody else). A joiner starts at the seq of his join.
    private static readonly string RoomHeadSql = $"""
        SELECT r."LastSeq" AS "Seq", r."Kind", r."Status",
               (CASE WHEN r."Kind" = '{ChatKinds.Trip}'
                     THEN (SELECT min(t."LastReadSeq") FROM "ChatRoomMembers" t WHERE t."RoomId" = r."Id" AND t."UserId" <> @me AND t."LeftAt" IS NULL)
                     ELSE (SELECT x."LastReadSeq" FROM "ChatRoomMembers" x WHERE x."RoomId" = r."Id" AND x."UserId" <> @me LIMIT 1)
                END) AS "PeerLastReadSeq"
        FROM "ChatRooms" r WHERE r."Id" = @room AND {MemberOf("r.\"Id\"")}
        """;

    public async Task<BuddyResult<ChatMessagesPageDto>> MessagesAsync(Guid me, Guid roomId, long? beforeSeq, long? afterSeq, int? limit, CancellationToken ct = default)
    {
        var head = (await db.Database.SqlQueryRaw<HeadRow>(RoomHeadSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(ct)).FirstOrDefault();
        if (head is null) return BuddyResult<ChatMessagesPageDto>.Fail(SocialErrorTypes.RoomNotFound);
        var take = limit is null ? SocialLimits.MessagesPageDefault : Math.Clamp(limit.Value, 1, SocialLimits.MessagesPageMax);
        // afterSeq reads forward (gap fill); otherwise the newest page before beforeSeq.
        var forward = afterSeq != null && beforeSeq == null;
        var sql = string.Format(MessagesSql, forward ? "ASC" : "DESC");
        var rows = await db.Database.SqlQueryRaw<MessageRow>(sql, Uuid("me", me), Uuid("room", roomId),
            Long("after", afterSeq ?? 0), Long("before", beforeSeq ?? long.MaxValue), Int("take", take)).ToListAsync(ct);
        var items = rows.Select(ToMessage).OrderBy(m => m.Seq).ToList();
        return BuddyResult<ChatMessagesPageDto>.Success(new ChatMessagesPageDto
        {
            Items = items,
            LastSeq = head.Seq,
            PeerLastReadSeq = head.Kind == ChatKinds.Trip || head.Status == ChatRoomStatuses.Active ? head.PeerLastReadSeq : null,
        });
    }

    // ------------------------------------------------------------------ mute (per member, per room)

    private const string MuteSql = """
        UPDATE "ChatRoomMembers" SET "Muted" = @muted WHERE "RoomId" = @room AND "UserId" = @me AND "LeftAt" IS NULL
        """;

    // No push from this room; unread, badges and the hub events continue. Idempotent.
    public async Task<BuddyResult<ChatRoomDto>> SetMuteAsync(Guid me, Guid roomId, bool muted, CancellationToken ct = default)
    {
        var changed = await db.Database.ExecuteSqlRawAsync(MuteSql, [Uuid("me", me), Uuid("room", roomId), Bool("muted", muted)], ct);
        if (changed == 0) return BuddyResult<ChatRoomDto>.Fail(SocialErrorTypes.RoomNotFound);
        return await RoomAsync(me, roomId, ct) is { } room
            ? BuddyResult<ChatRoomDto>.Success(room)
            : BuddyResult<ChatRoomDto>.Fail(SocialErrorTypes.RoomNotFound);
    }

    // ------------------------------------------------------------------ send mode (I-39)

    internal static readonly string SetSql = $"""
        UPDATE "ChatRooms" r SET "OnlyOwnerSends" = @on FROM "Trips" t
        WHERE r."Id" = @room AND r."Kind" = '{ChatKinds.Trip}' AND t."Id" = r."TripId" AND t."OwnerUserId" = @me
          AND {MemberOf("r.\"Id\"")} AND {SeekerSql} AND r."OnlyOwnerSends" <> @on
        RETURNING r."Id" AS "Value"
        """;

    internal static readonly string SettingSql = $"""
        SELECT r."Kind", r."OnlyOwnerSends", COALESCE(t."OwnerUserId" = @me, FALSE) AS "IsOwner"
        FROM "ChatRooms" r LEFT JOIN "Trips" t ON t."Id" = r."TripId"
        WHERE r."Id" = @room AND {MemberOf("r.\"Id\"")}
        """;

    // Trip owner only. One transaction under the room row lock (serialized with BumpSql); the same value again is a no-op.
    public async Task<BuddyResult<ChatRoomDto>> SetSendModeAsync(Guid me, Guid roomId, bool onlyOwner, CancellationToken ct = default)
    {
        var outcome = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var changed = (await db.Database.SqlQueryRaw<Guid>(SetSql, Uuid("me", me), Uuid("room", roomId), Bool("on", onlyOwner))
                .ToListAsync(c)).Count > 0;
            if (changed)
            {
                await groupChat.SendModeChangedAsync(roomId, me, onlyOwner, c);
                await tx.CommitAsync(c);
                return (string?)null;
            }
            var s = (await db.Database.SqlQueryRaw<SettingRow>(SettingSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(c)).FirstOrDefault();
            if (s is null) return SocialErrorTypes.RoomNotFound;
            // Not the owner, a direct room, or the value did not move (no longer a seeker).
            if (s.Kind != ChatKinds.Trip || !s.IsOwner || s.OnlyOwnerSends != onlyOwner) return SocialErrorTypes.NotAllowed;
            return null;
        }, ct, logger), (string?)SocialErrorTypes.TooManyRequests);
        if (outcome is not null) return BuddyResult<ChatRoomDto>.Fail(outcome);
        await afterCommit.FlushAsync(ct);
        return await RoomAsync(me, roomId, ct) is { } room
            ? BuddyResult<ChatRoomDto>.Success(room)
            : BuddyResult<ChatRoomDto>.Fail(SocialErrorTypes.RoomNotFound);
    }

    // ------------------------------------------------------------------ delete

    private static readonly string DeclineSql = $"""
        WITH r AS (
          UPDATE "ChatRooms" r SET "Status" = '{ChatRoomStatuses.Declined}', "DeclinedAt" = now()
          WHERE r."Id" = @room AND r."Kind" = '{ChatKinds.Direct}' AND r."Status" = '{ChatRoomStatuses.Request}' AND r."RequestedByUserId" <> @me
            AND {MemberOf("r.\"Id\"")}
          RETURNING r."Id")
        UPDATE "ChatRoomMembers" m SET "ListBucket" = '{ChatBuckets.Hidden}', "UnreadCount" = 0
        WHERE m."RoomId" IN (SELECT "Id" FROM r) AND m."UserId" = @me
        """;

    private static readonly string ClearSql = $"""
        UPDATE "ChatRoomMembers" m
        SET "ClearedUpToSeq" = (SELECT r."LastSeq" FROM "ChatRooms" r WHERE r."Id" = m."RoomId"), "ListBucket" = '{ChatBuckets.Hidden}', "UnreadCount" = 0,
            "LastReadSeq" = (SELECT r."LastSeq" FROM "ChatRooms" r WHERE r."Id" = m."RoomId")
        WHERE m."RoomId" = @room AND m."UserId" = @me AND m."LeftAt" IS NULL
          AND EXISTS (SELECT 1 FROM "ChatRooms" r WHERE r."Id" = m."RoomId" AND r."Kind" = '{ChatKinds.Direct}')
        """;

    public async Task<BuddyResult<bool>> DeleteRoomAsync(Guid me, Guid roomId, CancellationToken ct = default)
    {
        var state = (await db.Database.SqlQueryRaw<StateRow>(StateSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(ct)).FirstOrDefault();
        if (state is null) return BuddyResult<bool>.Fail(SocialErrorTypes.RoomNotFound);
        if (state.Kind == ChatKinds.Trip) return BuddyResult<bool>.Fail(SocialErrorTypes.NotAllowed);
        var done = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            if (state.Status == ChatRoomStatuses.Request && state.RequestedByUserId != me)
            {
                await db.Database.ExecuteSqlRawAsync(ShortenSql, [Uuid("me", me), Uuid("room", roomId)], c);
                await db.Database.ExecuteSqlRawAsync(DeclineSql, [Uuid("me", me), Uuid("room", roomId)], c);
            }
            else
            {
                await db.Database.ExecuteSqlRawAsync(ClearSql, [Uuid("me", me), Uuid("room", roomId)], c);
            }
            await tx.CommitAsync(c);
            return BuddyResult<bool>.Success(true);
        }, ct, logger));
        if (!done.Ok) return done;
        afterCommit.Clear();
        afterCommit.UnreadFor([me]);
        await afterCommit.FlushAsync(ct);
        return BuddyResult<bool>.Success(true);
    }

    // ------------------------------------------------------------------ mapping

    internal static ChatMessageDto ToMessage(MessageRow r) => new()
    {
        Seq = r.Seq,
        SenderId = r.SenderId,
        SenderName = r.SenderId is null ? null : SocialRules.BubbleName(r.SenderName),
        Text = r.Body,
        Masked = r.Masked,
        System = r.SystemKind,
        CreatedAt = Utc(r.CreatedAt),
        ExpiresAt = Utc(r.ExpiresAt),
        ClientMessageId = r.ClientMessageId,
    };

    internal sealed class RoomRow
    {
        public Guid RoomId { get; set; }
        public string Kind { get; set; } = ChatKinds.Direct;
        public string Status { get; set; } = ChatRoomStatuses.Active;
        public Guid? RequestedByUserId { get; set; }
        public long LastSeq { get; set; }
        public string? LastPreview { get; set; }
        public DateTime? LastMessageAt { get; set; }
        public Guid? TripId { get; set; }
        public DateTime? BlockedAt { get; set; }
        public long LastReadSeq { get; set; }
        public int UnreadCount { get; set; }
        public DateTime SortAt { get; set; }
        public DateTime? LeftAt { get; set; }
        public int SentCount { get; set; }
        public Guid? PeerId { get; set; }
        public string PeerName { get; set; } = string.Empty;
        public string? PeerUsername { get; set; }
        public string? PeerPhoto { get; set; }
        public string? PeerHomeCity { get; set; }
        public string? PeerGender { get; set; }
        public long? PeerLastReadSeq { get; set; }
        public bool PeerIsFriend { get; set; }
        public bool LastSenderBlocked { get; set; }
        public string? TripTitle { get; set; }
        public string? TripKind { get; set; }
        public bool ReadOnly { get; set; }
        public bool Muted { get; set; }
        public DateTime ListAt { get; set; }
        public int MemberCount { get; set; }
        public string?[]? MemberPhotos { get; set; }
        public string?[]? MemberNames { get; set; }
        public long? TripCityKey { get; set; }
        public bool OnlyOwnerSends { get; set; }
        public Guid? TripOwnerId { get; set; }
        public string? TripOwnerName { get; set; }
    }

    internal sealed class MessageRow
    {
        public long Seq { get; set; }
        public Guid? SenderId { get; set; }
        public string? SenderName { get; set; }
        public string Body { get; set; } = string.Empty;
        public bool Masked { get; set; }
        public string? SystemKind { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public Guid? ClientMessageId { get; set; }
    }

    private sealed class PairRow
    {
        public Guid TargetId { get; set; }
        public string TargetName { get; set; } = string.Empty;
        public string? TargetUsername { get; set; }
        public string? TargetPhoto { get; set; }
        public string? TargetHomeCity { get; set; }
        public string? TargetGender { get; set; }
        public string MessagePolicy { get; set; } = MessagePolicies.Everyone;
        public bool NotifyMessages { get; set; }
        public bool AreFriends { get; set; }
        public bool SharedTrip { get; set; }
        public bool JoinBlocks { get; set; }
        public Guid? RoomId { get; set; }
        public string? RoomStatus { get; set; }
        public Guid? RoomStarter { get; set; }
        public int Charged { get; set; }
    }

    private sealed class ChargedRow
    {
        public int Used { get; set; }
        public DateTime? Oldest { get; set; }
    }

    private sealed class ReceiverRow
    {
        public Guid UserId { get; set; }
        public bool Push { get; set; }
    }

    private sealed class StateRow
    {
        public string Status { get; set; } = string.Empty;
        public Guid? RequestedByUserId { get; set; }
        public long LastSeq { get; set; }
        public string Kind { get; set; } = string.Empty;
        public bool OwnerOnlyBlocks { get; set; }
        public bool ReadOnly { get; set; }
        public bool Held { get; set; }
        public DateTime? HeldUntil { get; set; }
        public DateTime Now { get; set; }
        public string? TripKind { get; set; }
        public DateTime? TripHiddenAt { get; set; }
        public string? TripState { get; set; }
    }

    private sealed class SettingRow
    {
        public string Kind { get; set; } = string.Empty;
        public bool OnlyOwnerSends { get; set; }
        public bool IsOwner { get; set; }
    }

    private sealed class BumpRow
    {
        public long Seq { get; set; }
        public string Status { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public DateTime? BlockedAt { get; set; }
        public string? OldStatus { get; set; }
    }

    private sealed class InsertedRow
    {
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
    }

    private sealed class CountRow
    {
        public int SentCount { get; set; }
        public long ReadBefore { get; set; }
    }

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
