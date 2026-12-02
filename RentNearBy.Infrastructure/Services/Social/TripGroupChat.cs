using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// The group chat of a plan or event. The room and the owner's member row exist from creation (no lazy room). Runs inside the
// caller's transaction; hub events go to SocialAfterCommit, flushed by the caller after its commit. Trip-room member rows are
// never written for unread: unread = LastSeq - max(LastReadSeq, JoinedSeq, FirstLiveSeq - 1). System lines never push.
public sealed class TripGroupChat(ApplicationDbContext db, SocialAfterCommit afterCommit) : ITripGroupChat
{
    private static readonly string EnsureRoomSql = $"""
        INSERT INTO "ChatRooms" ("Id", "Kind", "TripId", "Status", "LastSeq", "FirstLiveSeq", "CreatedAt")
        VALUES (gen_random_uuid(), '{ChatKinds.Trip}', @trip, '{ChatRoomStatuses.Active}', 0, 1, now())
        ON CONFLICT ("TripId") WHERE "Kind" = '{ChatKinds.Trip}' DO NOTHING
        """;

    private static readonly string RoomSql = $"""
        SELECT r."Id" AS "RoomId", r."LastSeq" FROM "ChatRooms" r WHERE r."TripId" = @trip AND r."Kind" = '{ChatKinds.Trip}'
        """;

    // One member (the owner at create, the joiner later); a member who left before comes back from the current seq.
    private static readonly string MemberSql = $"""
        INSERT INTO "ChatRoomMembers" AS cm ("RoomId", "UserId", "LastReadSeq", "UnreadCount", "ListBucket", "ClearedUpToSeq", "JoinedSeq", "SortAt", "Muted")
        VALUES (@room, @user, @seq, 0, '{ChatBuckets.Trips}', 0, @seq, now(), FALSE)
        ON CONFLICT ("RoomId", "UserId") DO UPDATE SET "LeftAt" = NULL, "ListBucket" = '{ChatBuckets.Trips}', "UnreadCount" = 0,
            "JoinedSeq" = EXCLUDED."JoinedSeq", "LastReadSeq" = EXCLUDED."LastReadSeq", "ClearedUpToSeq" = 0, "SentCount" = 0, "Muted" = FALSE
        WHERE cm."LeftAt" IS NOT NULL
        """;

    // Safety net of a room missed at create: the owner's row is there before the first joiner's.
    private static readonly string OwnerMemberSql = $"""
        INSERT INTO "ChatRoomMembers" ("RoomId", "UserId", "LastReadSeq", "UnreadCount", "ListBucket", "ClearedUpToSeq", "JoinedSeq", "SortAt", "Muted")
        SELECT @room, t."OwnerUserId", @seq, 0, '{ChatBuckets.Trips}', 0, @seq, now(), FALSE
        FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" IS NOT NULL
        ON CONFLICT ("RoomId", "UserId") DO NOTHING
        """;

    private const string NameSql = """SELECT COALESCE(u."Name", '') AS "Value" FROM "Users" u WHERE u."Id" = @user""";

    // One line per listed room and the room heads in one statement. Members whose read mark was at the head stay fully read,
    // so a system line never shows as unread to someone who had read everything.
    private static readonly string SystemLineSql = $"""
        WITH b AS (
          UPDATE "ChatRooms" SET "LastSeq" = "LastSeq" + 1, "LastMessageAt" = now(), "LastPreview" = @body
          WHERE "Id" = ANY(@rooms) RETURNING "Id", "LastSeq"),
        i AS (
          INSERT INTO "ChatMessages" ("RoomId", "Seq", "SenderId", "SystemKind", "ActorUserId", "Body", "Masked", "CreatedAt", "ExpiresAt")
          SELECT b."Id", b."LastSeq", NULL, @kind, @user, @body, FALSE, now(), now() + {Interval(SocialLimits.MessageLife)} FROM b
          RETURNING "RoomId", "Seq", "CreatedAt", "ExpiresAt"),
        rd AS (
          UPDATE "ChatRoomMembers" m SET "LastReadSeq" = b."LastSeq" FROM b
          WHERE m."RoomId" = b."Id" AND m."LeftAt" IS NULL AND m."LastReadSeq" >= b."LastSeq" - 1)
        SELECT i."RoomId", i."Seq", i."CreatedAt", i."ExpiresAt" FROM i
        """;

    private const string LiveMembersSql = """
        SELECT m."RoomId", m."UserId" FROM "ChatRoomMembers" m WHERE m."RoomId" = ANY(@rooms) AND m."LeftAt" IS NULL
        """;

    private static readonly string LeaveSql = $"""
        UPDATE "ChatRoomMembers" m SET "LeftAt" = now(), "ListBucket" = '{ChatBuckets.Hidden}', "UnreadCount" = 0
        FROM "ChatRooms" r
        WHERE r."Id" = m."RoomId" AND r."TripId" = ANY(@trips) AND r."Kind" = '{ChatKinds.Trip}' AND m."UserId" = @user AND m."LeftAt" IS NULL
        RETURNING m."RoomId", m."UserId", r."TripId"
        """;

    private static readonly string CloseAllSql = $"""
        UPDATE "ChatRoomMembers" m SET "LeftAt" = now(), "ListBucket" = '{ChatBuckets.Hidden}', "UnreadCount" = 0
        FROM "ChatRooms" r
        WHERE r."Id" = m."RoomId" AND r."TripId" = ANY(@trips) AND r."Kind" = '{ChatKinds.Trip}' AND m."LeftAt" IS NULL
        RETURNING m."RoomId", m."UserId", r."TripId"
        """;

    public async Task<Guid> OnOutingCreatedAsync(Guid tripId, Guid ownerId, CancellationToken ct = default)
    {
        var room = await EnsureRoomAsync(tripId, ct);
        await db.Database.ExecuteSqlRawAsync(MemberSql, [Uuid("room", room.RoomId), Uuid("user", ownerId), Long("seq", room.LastSeq)], ct);
        return room.RoomId;
    }

    public async Task<Guid> OnMemberJoinedAsync(Guid tripId, Guid userId, CancellationToken ct = default)
    {
        var room = await EnsureRoomAsync(tripId, ct);
        await db.Database.ExecuteSqlRawAsync(OwnerMemberSql, [Uuid("room", room.RoomId), Uuid("trip", tripId), Long("seq", room.LastSeq)], ct);
        await db.Database.ExecuteSqlRawAsync(MemberSql, [Uuid("room", room.RoomId), Uuid("user", userId), Long("seq", room.LastSeq)], ct);
        var name = await NameAsync(userId, ct);
        await SystemLinesAsync([room.RoomId], userId, ChatSystemKinds.Joined, $"{SocialRules.FirstName(name)} joined", ct);
        return room.RoomId;
    }

    public Task OnMemberGoneAsync(Guid tripId, Guid userId, CancellationToken ct = default) => OnMemberGoneFromAsync(userId, [tripId], ct);

    // Four statements whatever the number of outings: member rows end, the name, one "left" line per room, the live members.
    public async Task OnMemberGoneFromAsync(Guid userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        if (tripIds.Count == 0) return;
        var left = await db.Database.SqlQueryRaw<GoneRow>(LeaveSql, Uuids("trips", tripIds), Uuid("user", userId)).ToListAsync(ct);
        if (left.Count == 0) return;
        var name = await NameAsync(userId, ct);
        await SystemLinesAsync(left.Select(l => l.RoomId).ToList(), userId, ChatSystemKinds.Left, $"{SocialRules.FirstName(name)} left", ct);
        afterCommit.AddRange(left.Select(l => new SocialHubEvent(userId, SocialHubEventNames.DmRoomChanged,
            new { roomId = l.RoomId, status = ChatRoomStatuses.Active, @lock = ChatLocks.Left, tripId = l.TripId })));
        afterCommit.UnreadFor([userId]);
    }

    // Title, dates, place or seats changed: one hint per live member; the app re-reads the room head.
    public async Task OnOutingChangedAsync(Guid tripId, CancellationToken ct = default)
    {
        var room = (await db.Database.SqlQueryRaw<RoomRef>(RoomSql, Uuid("trip", tripId)).ToListAsync(ct)).FirstOrDefault();
        if (room is null) return;
        var members = await LiveMembersAsync([room.RoomId], ct);
        var payload = new { roomId = room.RoomId, status = ChatRoomStatuses.Active, tripId };
        afterCommit.AddRange(members.Select(m => new SocialHubEvent(m.UserId, SocialHubEventNames.DmRoomChanged, payload)));
    }

    public Task OnOutingDeletedAsync(Guid tripId, CancellationToken ct = default) => OnOutingsDeletedAsync([tripId], ct);

    // ONE statement whatever the number of outings; one payload object per room.
    public async Task OnOutingsDeletedAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        if (tripIds.Count == 0) return;
        var gone = await db.Database.SqlQueryRaw<GoneRow>(CloseAllSql, Uuids("trips", tripIds)).ToListAsync(ct);
        if (gone.Count == 0) return;
        foreach (var room in gone.GroupBy(g => (g.RoomId, g.TripId)))
        {
            var payload = new { roomId = room.Key.RoomId, status = ChatRoomStatuses.Active, @lock = ChatLocks.Left, tripId = room.Key.TripId };
            afterCommit.AddRange(room.Select(g => new SocialHubEvent(g.UserId, SocialHubEventNames.DmRoomChanged, payload)));
        }
        afterCommit.UnreadFor(gone.Select(g => g.UserId).Distinct());
    }

    // Hide and unhide: the send statement already refuses on a hidden outing; members get the new lock at once.
    public async Task OnOutingHiddenAsync(Guid tripId, bool hidden, CancellationToken ct = default)
    {
        var room = (await db.Database.SqlQueryRaw<RoomRef>(RoomSql, Uuid("trip", tripId)).ToListAsync(ct)).FirstOrDefault();
        if (room is null) return;
        var members = await LiveMembersAsync([room.RoomId], ct);
        var payload = new { roomId = room.RoomId, status = ChatRoomStatuses.Active, @lock = hidden ? OutingChatLocks.ReadOnly : ChatLocks.None, tripId };
        afterCommit.AddRange(members.Select(m => new SocialHubEvent(m.UserId, SocialHubEventNames.DmRoomChanged, payload)));
    }

    public async Task SendModeChangedAsync(Guid roomId, Guid ownerId, bool onlyOwner, CancellationToken ct = default)
    {
        var first = SocialRules.FirstName(await NameAsync(ownerId, ct));
        var members = await SystemLinesAsync([roomId], ownerId, ChatSystemKinds.SendMode, $"{first} changed who can send messages", ct);
        var payload = new { roomId, onlyOwnerSends = onlyOwner, ownerName = first };
        afterCommit.AddRange(members.Select(m => new SocialHubEvent(m.UserId, SocialHubEventNames.DmRoomSettings, payload)));
    }

    private async Task<RoomRef> EnsureRoomAsync(Guid tripId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(EnsureRoomSql, [Uuid("trip", tripId)], ct);
        return (await db.Database.SqlQueryRaw<RoomRef>(RoomSql, Uuid("trip", tripId)).ToListAsync(ct)).First();
    }

    private async Task<string?> NameAsync(Guid userId, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<string>(NameSql, Uuid("user", userId)).ToListAsync(ct)).FirstOrDefault();

    private Task<List<RoomMember>> LiveMembersAsync(IReadOnlyCollection<Guid> rooms, CancellationToken ct)
        => db.Database.SqlQueryRaw<RoomMember>(LiveMembersSql, Uuids("rooms", rooms)).ToListAsync(ct);

    // Two statements for any number of rooms. One payload object for every member of a room: the hub flush sends it in one
    // Groups call. Returns the live members of the rooms.
    private async Task<List<RoomMember>> SystemLinesAsync(IReadOnlyCollection<Guid> rooms, Guid userId, string kind, string body, CancellationToken ct)
    {
        var lines = await db.Database.SqlQueryRaw<LineRow>(SystemLineSql,
            Uuids("rooms", rooms), Uuid("user", userId), Text("kind", kind), Text("body", body)).ToListAsync(ct);
        var members = await LiveMembersAsync(rooms, ct);
        var byRoom = members.ToLookup(m => m.RoomId, m => m.UserId);
        foreach (var line in lines)
        {
            var message = new ChatMessageDto
            {
                Seq = line.Seq, Text = body, System = kind, CreatedAt = Utc(line.CreatedAt), ExpiresAt = Utc(line.ExpiresAt),
            };
            var payload = new { roomId = line.RoomId, kind = ChatKinds.Trip, roomStatus = ChatRoomStatuses.Active, message };
            afterCommit.AddRange(byRoom[line.RoomId].Select(u => new SocialHubEvent(u, SocialHubEventNames.DmMessage, payload)));
        }
        return members;
    }

    private sealed class RoomRef
    {
        public Guid RoomId { get; set; }
        public long LastSeq { get; set; }
    }

    private sealed class RoomMember
    {
        public Guid RoomId { get; set; }
        public Guid UserId { get; set; }
    }

    private sealed class GoneRow
    {
        public Guid RoomId { get; set; }
        public Guid UserId { get; set; }
        public Guid TripId { get; set; }
    }

    private sealed class LineRow
    {
        public Guid RoomId { get; set; }
        public long Seq { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
    }
}
