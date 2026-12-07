using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.TaxiRequests;

namespace RentNearBy.Infrastructure.Services.Social;

// POST /social/reports: a plan or event (only by someone who can see it, IOutingAccess; never by its owner) or a message, with
// a chat snapshot; the snapshot of a person report from a chat; the reason WrongGender sets UserProfiles.GenderReviewAt when
// filed by the outing owner or by 2 Joined members of a gender-limited outing; the admin reads. Reports go to the admin queue
// only (ListingReports, existing pending-unique index); at most OutingLimits.ReportsPerDay per reporter in 24 h (SQL, durable).
public sealed class SocialReportService(ApplicationDbContext db, IOutingAccess access, IUserBlockService blocks, ILogger<SocialReportService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string ReporterSql = $"""
        SELECT rr."Name" AS "ReasonName", COALESCE(me."Name", '') AS "ReporterName", me."PhoneNumber" AS "ReporterMobile",
               COALESCE(t."Name", '') AS "TargetName", t."PhoneNumber" AS "TargetMobile", t."Username" AS "TargetUsername"
        FROM (SELECT 1) one
        LEFT JOIN "ReportReasons" rr ON rr."Id" = @reason AND rr."Scope" = '{ReportScopes.User}'
        LEFT JOIN "Users" me ON me."Id" = @me
        LEFT JOIN "Users" t ON t."Id" = @him
        """;

    private static readonly string TripHeadSql = $"""
        SELECT t."OwnerUserId" AS "Owner", t."Kind" FROM "Trips" t WHERE t."Id" = @trip AND t."State" <> '{OutingStates.Deleted}'
        """;

    // The reported message (any expiry): its sender comes from the row, never from the client.
    private static readonly string MessageSql = $"""
        SELECT m."SenderId" AS "Value" FROM "ChatMessages" m
        WHERE m."RoomId" = @room AND m."Seq" = @seq AND {SocialChatService.MemberOf("m.\"RoomId\"")}
        """;

    private static readonly string IsMemberSql = $"""SELECT {SocialChatService.MemberOf("@room")} AS "Value" """;

    // The durable per-reporter cap and the insert in one statement; a capped call inserts nothing.
    private static readonly string InsertReportSql = $"""
        WITH cap AS (
          SELECT count(*) AS n FROM "ListingReports" c WHERE c."ReporterUserId" = @me AND c."CreatedAt" > now() - interval '24 hours'),
        ins AS (
          INSERT INTO "ListingReports" ("Id", "ListingId", "ListingType", "ReporterUserId", "ReporterName", "ReporterMobile",
                                        "ReportedUserId", "ReportedName", "ReportedMobile", "ReasonId", "Details", "Status", "CreatedAt",
                                        "ReportedUsername", "Context", "MessageSeq")
          SELECT gen_random_uuid(), @listing, @type, @me, @reporterName, @reporterMobile, @him, @targetName, @targetMobile, @reason,
                 @details, 'Pending', now(), @username, NULL, @seq
          WHERE (SELECT n FROM cap) < {OutingLimits.ReportsPerDay}
          ON CONFLICT ("ReporterUserId", "ListingId") WHERE "Status" = 'Pending' DO NOTHING
          RETURNING "Id")
        SELECT ((SELECT n FROM cap) >= {OutingLimits.ReportsPerDay}) AS "Capped", (SELECT ins."Id" FROM ins) AS "ReportId"
        """;

    // The owner arm of the WrongGender rule (params @me = the reporter, @him = the person), the ONE text both report routes use
    // (the plan / chat report here and the person report of UserReportService).
    public static readonly string WrongGenderOwnerArm = $"""
        EXISTS (SELECT 1 FROM "Trips" t
                  WHERE t."OwnerUserId" = @me AND t."JoinGender" <> '{JoinGenders.Anyone}' AND t."State" = '{OutingStates.Active}'
                    AND (EXISTS (SELECT 1 FROM "TripMembers" m WHERE m."TripId" = t."Id" AND m."UserId" = @him
                                 AND m."Status" IN ('{TripMemberStatuses.Joined}', '{TripMemberStatuses.Left}', '{TripMemberStatuses.Removed}'))
                         OR EXISTS (SELECT 1 FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."RequesterId" = @him
                                    AND r."Status" IN ('{JoinRequestStatuses.Waiting}', '{JoinRequestStatuses.Declined}', '{JoinRequestStatuses.Closed}'))))
        """;

    // WrongGender: the reporter owns a live gender-limited outing the person joined, left or was removed from, or asked to join
    // (waiting, declined or closed: the owner may decline or remove before he reports), or 2 distinct reporters with a pending
    // WrongGender report share a live gender-limited outing with him as Joined members. It stays set until an admin clears it
    // (PUT /admin/users/{id}/identity).
    public static readonly string WrongGenderSql = $"""
        UPDATE "UserProfiles" p SET "GenderReviewAt" = now(), "UpdatedAt" = now()
        WHERE p."UserId" = @him AND p."GenderReviewAt" IS NULL AND (
          {WrongGenderOwnerArm}
          OR (SELECT count(DISTINCT lr."ReporterUserId") FROM "ListingReports" lr
              WHERE lr."ReportedUserId" = @him AND lr."ReasonId" = @wrongGender AND lr."Status" = 'Pending'
                AND EXISTS (SELECT 1 FROM "Trips" t
                            JOIN "TripMembers" rm ON rm."TripId" = t."Id" AND rm."UserId" = lr."ReporterUserId"
                                 AND rm."Status" = '{TripMemberStatuses.Joined}'
                            WHERE t."JoinGender" <> '{JoinGenders.Anyone}' AND t."State" = '{OutingStates.Active}'
                              AND (t."OwnerUserId" = @him OR EXISTS (SELECT 1 FROM "TripMembers" hm WHERE hm."TripId" = t."Id"
                                   AND hm."UserId" = @him AND hm."Status" = '{TripMemberStatuses.Joined}')))) >= 2)
        RETURNING p."UserId" AS "Value"
        """;

    // The reported seq +-15 plus the newest 20, at most 50, ignoring ExpiresAt.
    private static readonly string SnapshotRowsSql = $"""
        SELECT x."Seq", x."SenderId", x."SenderName", x."Body", x."CreatedAt" FROM (
          SELECT m."Seq", m."SenderId", COALESCE(u."Name", '') AS "SenderName", m."Body", m."CreatedAt"
          FROM "ChatMessages" m LEFT JOIN "Users" u ON u."Id" = m."SenderId"
          WHERE m."RoomId" = @room AND (m."Seq" BETWEEN @anchor - {SocialLimits.SnapshotAround} AND @anchor + {SocialLimits.SnapshotAround}
                OR m."Seq" > (SELECT r."LastSeq" FROM "ChatRooms" r WHERE r."Id" = @room) - {SocialLimits.SnapshotNewest})
          ORDER BY m."Seq" DESC LIMIT {SocialLimits.SnapshotMax}) x
        ORDER BY x."Seq"
        """;

    private const string InsertSnapshotSql = """
        INSERT INTO "MessageSnapshots" ("Id", "ReportId", "RoomId", "TakenForUserId", "AboutUserId", "AnchorSeq", "MessagesJson", "CreatedAt", "PurgeAt")
        VALUES (gen_random_uuid(), @report, @room, @me, @him, @anchor, @json::jsonb, now(), now() + interval '90 days')
        """;

    private static readonly string DirectRoomSql = $"""
        SELECT r."Id" AS "Value" FROM "ChatRooms" r
        WHERE r."Kind" = '{ChatKinds.Direct}' AND r."PairLowId" = LEAST(@me, @him) AND r."PairHighId" = GREATEST(@me, @him)
          AND {SocialChatService.MemberOf("r.\"Id\"")}
        """;

    public async Task<BuddyResult<SocialReportedDto>> ReportAsync(Guid me, SocialReportRequest r, CancellationToken ct = default)
    {
        Guid him, listing;
        string type;
        long? seq = null;
        if (SocialReportTypes.IsOuting(r.Scope))
        {
            if (r.TripId is not { } tripId) return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.TripNotFound);
            var role = await access.RoleAsync(me, tripId, ct);
            if (role is OutingRole.None or OutingRole.Owner) return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.TripNotFound);
            var head = (await db.Database.SqlQueryRaw<TripHead>(TripHeadSql, Uuid("trip", tripId)).ToListAsync(ct)).FirstOrDefault();
            if (head?.Owner is not { } owner) return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.TripNotFound);
            him = owner;
            listing = tripId;
            type = SocialReportTypes.OfKind(head.Kind);
        }
        else if (r.Scope == SocialReportTypes.Message)
        {
            if (r.RoomId is not { } roomId || r.Seq is not { } s) return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.RoomNotFound);
            var member = (await db.Database.SqlQueryRaw<bool>(IsMemberSql, Uuid("me", me), Uuid("room", roomId)).ToListAsync(ct)).FirstOrDefault();
            if (!member) return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.RoomNotFound);
            var sender = (await db.Database.SqlQueryRaw<Guid?>(MessageSql, Uuid("me", me), Uuid("room", roomId), Long("seq", s)).ToListAsync(ct)).FirstOrDefault();
            if (sender is not { } senderId || senderId == me) return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.MessageGone);
            him = senderId;
            listing = roomId;
            type = SocialReportTypes.Message;
            seq = s;
        }
        else return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.InvalidPlan, new { field = "scope" });

        var info = (await db.Database.SqlQueryRaw<ReporterRow>(ReporterSql, Uuid("reason", r.ReasonId), Uuid("me", me), Uuid("him", him)).ToListAsync(ct))[0];
        if (info.ReasonName is null) return BuddyResult<SocialReportedDto>.Fail(BuddyErrorTypes.InvalidReason);

        var capped = false;
        var refused = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var inserted = (await db.Database.SqlQueryRaw<InsertRow>(InsertReportSql,
                Uuid("listing", listing), Text("type", type), Uuid("me", me), Text("reporterName", info.ReporterName),
                Text("reporterMobile", info.ReporterMobile ?? string.Empty), Uuid("him", him), Text("targetName", info.TargetName),
                Text("targetMobile", info.TargetMobile ?? string.Empty), Uuid("reason", r.ReasonId),
                Text("details", RentNearBy.Core.Models.Friends.FriendRules.ReportDetails(r.ReasonId, r.Note)), NullText("username", info.TargetUsername),
                new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = (object?)seq ?? DBNull.Value }).ToListAsync(c)).First();
            capped = inserted.Capped;
            if (capped) return true;
            if (inserted.ReportId is { } reportId && seq is { } anchor) await SnapshotAsync(reportId, listing, me, him, anchor, c);
            if (r.ReasonId == SocialReportReasons.WrongGenderId) await ApplyWrongGenderAsync(me, him, c);
            await tx.CommitAsync(c);
            return false;
        }, ct, logger), true);
        if (refused)
            return BuddyResult<SocialReportedDto>.Fail(SocialErrorTypes.TooManyRequests,
                capped ? await RentNearBy.Infrastructure.Services.Buddy.Be1.UserReportService.CapDataAsync(db, me, ct) : null);

        var blocked = false;
        if (r.AlsoBlock)
        {
            var outcome = await blocks.BlockAsync(me, him, ct);
            blocked = outcome.Result == BlockResult.Done;
        }
        return BuddyResult<SocialReportedDto>.Success(new SocialReportedDto { Reported = true, Blocked = blocked });
    }

    // Also called after a person report (POST /users/{id}/report) with the reason WrongGender. ONE statement on the caller's
    // context; true = the review mark was set now.
    public async Task<bool> ApplyWrongGenderAsync(Guid me, Guid him, CancellationToken ct = default)
    {
        var set = await db.Database.SqlQueryRaw<Guid>(WrongGenderSql,
            Uuid("me", me), Uuid("him", him), Uuid("wrongGender", SocialReportReasons.WrongGenderId)).ToListAsync(ct);
        if (set.Count > 0) logger.LogInformation("social.gender_review.set {UserId}", him);
        return set.Count > 0;
    }

    // POST /users/{id}/report with context Chat: the newest 50 messages of their direct room go with the pending report.
    public async Task AttachChatSnapshotAsync(Guid me, Guid him, CancellationToken ct = default)
    {
        var room = (await db.Database.SqlQueryRaw<Guid>(DirectRoomSql, Uuid("me", me), Uuid("him", him)).ToListAsync(ct)).FirstOrDefault();
        if (room == Guid.Empty) return;
        var reportId = await db.ListingReports.AsNoTracking()
            .Where(x => x.ReporterUserId == me && x.ListingId == him && x.Status == "Pending" && x.ListingType == ReportScopes.User)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        if (reportId is not { } id) return;
        if (await db.Set<MessageSnapshot>().AnyAsync(s => s.ReportId == id, ct)) return;
        var last = await db.Set<ChatRoom>().Where(x => x.Id == room).Select(x => x.LastSeq).FirstAsync(ct);
        await SnapshotAsync(id, room, me, him, last, ct, anchored: false);
    }

    private async Task SnapshotAsync(Guid reportId, Guid roomId, Guid me, Guid him, long anchor, CancellationToken ct, bool anchored = true)
    {
        var rows = await db.Database.SqlQueryRaw<SnapRow>(SnapshotRowsSql, Uuid("room", roomId), Long("anchor", anchor)).ToListAsync(ct);
        var json = JsonSerializer.Serialize(rows.Select(m => new
        {
            seq = m.Seq, senderId = m.SenderId, senderName = m.SenderName, text = m.Body, createdAt = Utc(m.CreatedAt),
        }), Json);
        await db.Database.ExecuteSqlRawAsync(InsertSnapshotSql,
        [
            Uuid("report", reportId), Uuid("room", roomId), Uuid("me", me), Uuid("him", him),
            new NpgsqlParameter("anchor", NpgsqlDbType.Bigint) { Value = anchored ? anchor : (object)DBNull.Value },
            Text("json", json),
        ], ct);
    }

    // GET /admin/reports/{id}/snapshot. null = none. The read is audited by the handler (AdminActionLog, the one writer).
    public async Task<MessageSnapshotDto?> AdminSnapshotAsync(Guid reportId, CancellationToken ct = default)
    {
        var s = await db.Set<MessageSnapshot>().AsNoTracking().FirstOrDefaultAsync(x => x.ReportId == reportId, ct);
        if (s is null) return null;
        var reportedSeq = await db.ListingReports.AsNoTracking().Where(x => x.Id == reportId).Select(x => x.MessageSeq).FirstOrDefaultAsync(ct);
        var items = JsonSerializer.Deserialize<List<SnapItem>>(s.MessagesJson, Json) ?? [];
        return new MessageSnapshotDto
        {
            Id = s.Id, RoomId = s.RoomId, AnchorSeq = s.AnchorSeq, CreatedAt = Utc(s.CreatedAt),
            Messages = items.Select(m => new SnapshotMessageDto
            {
                Seq = m.Seq, SenderId = m.SenderId, SenderName = m.SenderName ?? string.Empty, Text = m.Text ?? string.Empty,
                CreatedAt = Utc(m.CreatedAt), IsReported = reportedSeq is { } rs && rs == m.Seq,
            }).ToList(),
        };
    }

    // Admin report rows: messageSeq, hasSnapshot and the plan / event block (two batched reads per page).
    public async Task EnrichAdminAsync(IReadOnlyList<(ListingReport Report, AdminListingReportDto Dto)> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return;
        var ids = rows.Select(r => r.Report.Id).ToList();
        var withSnapshot = (await db.Set<MessageSnapshot>().AsNoTracking()
            .Where(s => s.ReportId != null && ids.Contains(s.ReportId.Value)).Select(s => s.ReportId!.Value).ToListAsync(ct)).ToHashSet();
        var tripIds = rows.Where(r => IsOuting(r.Report.ListingType)).Select(r => r.Report.ListingId).Distinct().ToList();
        var outings = await db.Trips.AsNoTracking().Where(t => tripIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Title, t.CityName, t.About, t.Visibility, t.Kind, t.MeetName, t.MeetDetail, t.MeetLandmark }).ToDictionaryAsync(t => t.Id, ct);
        foreach (var (report, dto) in rows)
        {
            dto.MessageSeq = report.MessageSeq;
            dto.HasSnapshot = withSnapshot.Contains(report.Id);
            if (IsOuting(report.ListingType) && outings.TryGetValue(report.ListingId, out var o))
                dto.TripPost = new ReportTripPostDto
                {
                    TripId = o.Id, Title = o.Title, CityNames = [o.CityName], Text = o.About,
                    Visibility = OutingVisibilities.ToWire(o.Visibility),
                    MeetName = o.Kind == OutingKinds.Ride ? o.MeetName : null,
                    MeetDetail = o.Kind == OutingKinds.Ride ? o.MeetDetail : null,
                    MeetLandmark = o.Kind == OutingKinds.Ride ? o.MeetLandmark : null,
                };
        }
    }

    public static bool IsOuting(string listingType) => SocialReportTypes.IsOuting(listingType);

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    private static NpgsqlParameter Text(string name, string value) => new(name, NpgsqlDbType.Text) { Value = value };

    private static NpgsqlParameter NullText(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Long(string name, long value) => new(name, NpgsqlDbType.Bigint) { Value = value };

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private sealed class TripHead
    {
        public Guid? Owner { get; set; }
        public string Kind { get; set; } = OutingKinds.Plan;
    }

    private sealed class InsertRow
    {
        public bool Capped { get; set; }
        public Guid? ReportId { get; set; }
    }

    private sealed class ReporterRow
    {
        public string? ReasonName { get; set; }
        public string ReporterName { get; set; } = string.Empty;
        public string? ReporterMobile { get; set; }
        public string TargetName { get; set; } = string.Empty;
        public string? TargetMobile { get; set; }
        public string? TargetUsername { get; set; }
    }

    private sealed class SnapRow
    {
        public long Seq { get; set; }
        public Guid? SenderId { get; set; }
        public string SenderName { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }

    private sealed class SnapItem
    {
        public long Seq { get; set; }
        public Guid? SenderId { get; set; }
        public string? SenderName { get; set; }
        public string? Text { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
