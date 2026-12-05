using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;

namespace RentNearBy.Infrastructure.Services.Buddy.Be1;

public enum ReportFiled { Filed, InvalidReason, Capped }

// Person report, report reasons, admin social hold and the person-report counts. A report goes to the admin queue only.
public sealed class UserReportService(ApplicationDbContext db, IRabbitMqPublisher publisher, IMemoryCache cache, ILogger<UserReportService> logger)
{
    public const string ReasonsCacheKey = "report_reasons_user";
    private static readonly TimeSpan ReasonsTtl = TimeSpan.FromHours(24);

    private static readonly string ReportStateSql = $"""
        SELECT rr."Name" AS "ReasonName",
               me."Name" AS "ReporterName", me."PhoneNumber" AS "ReporterMobile",
               t."Id" AS "TargetId", t."Name" AS "TargetName", t."PhoneNumber" AS "TargetMobile", t."Username" AS "TargetUsername"
        FROM (SELECT 1) one
        LEFT JOIN "ReportReasons" rr ON rr."Id" = @reason AND rr."Scope" = '{ReportScopes.User}'
        LEFT JOIN "Users" me ON me."Id" = @me
        LEFT JOIN "Users" t ON t."Id" = @him
        """;

    // Durable per-reporter cap (ARCH 5.8 c): counted from ListingReports.CreatedAt, a Redis flush never lifts it.
    internal static readonly string UnderCapSql = $"""
        (SELECT count(*) FROM "ListingReports" c WHERE c."ReporterUserId" = @me AND c."CreatedAt" > now() - interval '24 hours') < {OutingLimits.ReportsPerDay}
        """;

    private static readonly string CappedSql = $"""SELECT NOT {UnderCapSql} AS "Value" """;

    private static readonly string InsertReportSql = $"""
        INSERT INTO "ListingReports" ("Id", "ListingId", "ListingType", "ReporterUserId", "ReporterName", "ReporterMobile",
                                      "ReportedUserId", "ReportedName", "ReportedMobile", "ReasonId", "Details", "Status", "CreatedAt",
                                      "ReportedUsername", "Context")
        SELECT gen_random_uuid(), @him, '{ReportScopes.User}', @me, @reporterName, @reporterMobile,
               @him, @targetName, @targetMobile, @reason, @details, 'Pending', now(), @username, @context
        WHERE {UnderCapSql}
        ON CONFLICT ("ReporterUserId", "ListingId") WHERE "Status" = 'Pending' DO NOTHING
        """;

    // ARCH 5.19: a reporter counts only when his account is older than 7 days, he is not on hold himself, and he has an
    // interaction edge with the target (shared outing, shared chat room, a join or friend request either way). The automatic
    // hold is PROVISIONAL (72 h), stops new outbound contact only, and never shortens a longer (admin) hold.
    internal static readonly string AutoHoldSql = $"""
        UPDATE "Users" SET "FriendRequestsHeldUntil" = now() + interval '{FriendLimits.AutoHoldProvisionalHours} hours'
        WHERE "Id" = @him AND ("FriendRequestsHeldUntil" IS NULL OR "FriendRequestsHeldUntil" < now())
          AND (SELECT count(DISTINCT r."ReporterUserId") FROM "ListingReports" r
               JOIN "Users" ru ON ru."Id" = r."ReporterUserId"
               WHERE r."ReportedUserId" = @him AND r."ListingType" = '{ReportScopes.User}'
                 AND r."CreatedAt" > now() - {FriendDb.Days(FriendLimits.AutoHoldWindow)}
                 AND ru."CreatedAt" < now() - interval '{FriendLimits.AutoHoldReporterMinAgeDays} days'
                 AND (ru."FriendRequestsHeldUntil" IS NULL OR ru."FriendRequestsHeldUntil" < now())
                 AND (EXISTS (SELECT 1 FROM {FriendSql.FriendRequests} q
                              WHERE q."PairLowId" = LEAST(@him, ru."Id") AND q."PairHighId" = GREATEST(@him, ru."Id"))
                      OR EXISTS (SELECT 1 FROM "TripJoinRequests" j
                                 WHERE (j."RequesterId" = ru."Id" AND j."OwnerUserId" = @him) OR (j."RequesterId" = @him AND j."OwnerUserId" = ru."Id"))
                      OR EXISTS (SELECT 1 FROM "ChatRoomMembers" a JOIN "ChatRoomMembers" b ON b."RoomId" = a."RoomId"
                                 WHERE a."UserId" = ru."Id" AND b."UserId" = @him)
                      OR EXISTS (SELECT 1 FROM "TripMembers" m JOIN "Trips" t ON t."Id" = m."TripId"
                                 WHERE (m."UserId" = ru."Id" AND (t."OwnerUserId" = @him
                                          OR EXISTS (SELECT 1 FROM "TripMembers" m2 WHERE m2."TripId" = m."TripId" AND m2."UserId" = @him)))
                                    OR (m."UserId" = @him AND t."OwnerUserId" = ru."Id")))) >= {FriendLimits.AutoHoldReporters}
        """;

    // ARCH 5.5 (b): a WrongGender report by the owner of a gender-limited outing the target is or was a member of (Joined, or
    // already Removed / Left: the owner usually removes first) or asked to join (waiting, declined or closed: the owner may
    // decline first), or by 2 distinct Joined members of a gender-limited outing the target is in, puts the target's gender
    // under review (Anyone outings only until cleared). The owner arm is SocialReportService.WrongGenderOwnerArm, shared.
    internal static readonly string GenderReviewSql = $"""
        UPDATE "UserProfiles" p SET "GenderReviewAt" = now()
        WHERE p."UserId" = @him AND p."GenderReviewAt" IS NULL
          AND ({Social.SocialReportService.WrongGenderOwnerArm}
               OR EXISTS (SELECT 1 FROM "Trips" t
                          JOIN "TripMembers" tm ON tm."TripId" = t."Id" AND tm."UserId" = @him
                          WHERE t."JoinGender" <> 'A' AND t."State" = '{OutingStates.Active}' AND (tm."Status" = '{TripMemberStatuses.Joined}' OR t."OwnerUserId" = @him)
                            AND (SELECT count(DISTINCT r."ReporterUserId") FROM "ListingReports" r
                                 JOIN "TripMembers" rm ON rm."TripId" = t."Id" AND rm."UserId" = r."ReporterUserId"
                                                       AND rm."Status" = '{TripMemberStatuses.Joined}'
                                 WHERE r."ReportedUserId" = @him AND r."ListingType" = '{ReportScopes.User}'
                                   AND r."ReasonId" = @wrongGender AND r."Status" = 'Pending') >= 2))
        """;

    private static readonly string CountsSql = $"""
        SELECT (SELECT count(*) FROM "ListingReports" r WHERE r."ReportedUserId" = @him AND r."ListingType" = '{ReportScopes.User}'
                  AND r."CreatedAt" > now() - interval '30 days')::int AS "Reports30d",
               (SELECT count(DISTINCT r."ReporterUserId") FROM "ListingReports" r WHERE r."ReportedUserId" = @him
                  AND r."ListingType" = '{ReportScopes.User}' AND r."CreatedAt" > now() - interval '30 days')::int AS "Reporters30d",
               (SELECT count(*) FROM "UserBlocks" b WHERE b."BlockedId" = @him AND b."CreatedAt" > now() - interval '30 days')::int AS "BlocksReceived30d",
               (SELECT count(*) FROM {FriendSql.FriendRequests} q WHERE q."FromUserId" = @him AND q."CreatedAt" > now() - interval '7 days')::int AS "RequestsSent7d",
               (SELECT count(*) FROM {FriendSql.FriendRequests} q WHERE q."FromUserId" = @him AND q."CreatedAt" > now() - interval '7 days'
                  AND q."Status" = '{FriendRequestStatuses.Accepted}')::int AS "RequestsAccepted7d"
        """;

    // Seconds until the daily report cap has a free slot again.
    private static readonly string CapWaitSql = $"""
        SELECT CEIL(EXTRACT(EPOCH FROM (c."CreatedAt" + interval '24 hours' - now())))::int AS "Value"
        FROM "ListingReports" c WHERE c."ReporterUserId" = @me AND c."CreatedAt" > now() - interval '24 hours'
        ORDER BY c."CreatedAt" DESC OFFSET {OutingLimits.ReportsPerDay - 1} LIMIT 1
        """;

    // Data of a daily-cap refusal; null = the reporter is not at the cap (the refusal was something else).
    internal static async Task<object?> CapDataAsync(ApplicationDbContext db, Guid me, CancellationToken ct)
    {
        var left = await db.Database.SqlQueryRaw<int>(CapWaitSql, FriendDb.Uuid("me", me)).ToListAsync(ct);
        return left.Count == 0 ? null : new { scope = "daily", retryAfterSeconds = Math.Max(1, left[0]) };
    }

    public Task<object?> DailyCapDataAsync(Guid me, CancellationToken ct = default) => CapDataAsync(db, me, ct);

    public async Task<ReportFiled> ReportAsync(Guid me, Guid him, Guid reasonId, string? note, string? context, CancellationToken ct = default)
    {
        var s = (await db.Database.SqlQueryRaw<ReportState>(ReportStateSql,
            FriendDb.Uuid("reason", reasonId), FriendDb.Uuid("me", me), FriendDb.Uuid("him", him)).ToListAsync(ct))[0];
        if (s.ReasonName is null) return ReportFiled.InvalidReason;
        if (s.TargetId is null) return ReportFiled.Filed;

        var inserted = await db.Database.ExecuteSqlRawAsync(InsertReportSql,
        [
            FriendDb.Uuid("him", him), FriendDb.Uuid("me", me), FriendDb.Text("reporterName", s.ReporterName ?? "Unknown"),
            FriendDb.Text("reporterMobile", s.ReporterMobile ?? string.Empty), FriendDb.Text("targetName", s.TargetName ?? "Unknown"),
            FriendDb.Text("targetMobile", s.TargetMobile ?? string.Empty), FriendDb.Uuid("reason", reasonId),
            FriendDb.Text("details", FriendRules.ReportDetails(reasonId, note)),
            NullableText("username", s.TargetUsername), NullableText("context", context),
        ], ct);
        if (inserted == 0)
            return (await db.Database.SqlQueryRaw<bool>(CappedSql, FriendDb.Uuid("me", me)).ToListAsync(ct)).FirstOrDefault()
                ? ReportFiled.Capped
                : ReportFiled.Filed;

        await db.Database.ExecuteSqlRawAsync(AutoHoldSql, [FriendDb.Uuid("him", him)], ct);
        if (reasonId == SocialReportReasons.WrongGenderId)
            await db.Database.ExecuteSqlRawAsync(GenderReviewSql,
                [FriendDb.Uuid("him", him), FriendDb.Uuid("me", me), FriendDb.Uuid("wrongGender", SocialReportReasons.WrongGenderId)], ct);

        var message = new ReportFiledMessage
        {
            ListingId = him,
            ListingType = ReportScopes.User,
            ReasonName = s.ReasonName,
            ListingTitle = $"{s.TargetName} ({s.TargetUsername})",
        };
        try
        {
            await publisher.PublishAsync("report.filed", JsonSerializer.Serialize(message));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "buddy.report.publish_failed");
        }
        return ReportFiled.Filed;
    }

    public async Task<IReadOnlyList<UserReportReasonDto>> ReasonsAsync(CancellationToken ct = default)
    {
        if (cache.TryGetValue(ReasonsCacheKey, out IReadOnlyList<UserReportReasonDto>? cached) && cached is not null) return cached;
        var reasons = await db.ReportReasons.AsNoTracking()
            .Where(r => r.Scope == ReportScopes.User)
            .OrderBy(r => r.SortOrder)
            .Select(r => new UserReportReasonDto { Id = r.Id, Name = r.Name, Description = r.Description })
            .ToListAsync(ct);
        cache.Set(ReasonsCacheKey, (IReadOnlyList<UserReportReasonDto>)reasons, ReasonsTtl);
        return reasons;
    }

    // PUT /admin/users/{id}/social-hold: the one hold column; the caller writes the audit row in the same transaction. null = unknown user.
    public async Task<SocialHoldDto?> SetHoldAsync(Guid userId, DateTime? until, CancellationToken ct = default)
    {
        var value = until is null ? (DateTime?)null : DateTime.SpecifyKind(until.Value, DateTimeKind.Utc);
        var n = await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.FriendRequestsHeldUntil, value), ct);
        return n == 0 ? null : new SocialHoldDto { UserId = userId, FriendRequestsHeldUntil = value };
    }

    public async Task<PersonReportCountsDto> CountsAsync(Guid userId, CancellationToken ct = default)
        => (await db.Database.SqlQueryRaw<PersonReportCountsDto>(CountsSql, FriendDb.Uuid("him", userId)).ToListAsync(ct))[0];

    private static Npgsql.NpgsqlParameter NullableText(string name, string? value)
        => new(name, NpgsqlTypes.NpgsqlDbType.Varchar) { Value = (object?)value ?? DBNull.Value };

    private sealed class ReportState
    {
        public string? ReasonName { get; set; }
        public string? ReporterName { get; set; }
        public string? ReporterMobile { get; set; }
        public Guid? TargetId { get; set; }
        public string? TargetName { get; set; }
        public string? TargetMobile { get; set; }
        public string? TargetUsername { get; set; }
    }
}
