using System.Security.Claims;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

// Admin side of the social feature (AdminOnly): report snapshot read (audited), outing hide / unhide with a required reason
// (audited in the same transaction), identity correction, the feedback list and clear.
public static class SocialAdminHandlers
{
    public static async Task<IResult> Snapshot(Guid id, HttpContext http, ApplicationDbContext db, SocialReportService reports, CancellationToken ct)
    {
        var dto = await reports.AdminSnapshotAsync(id, ct);
        if (dto is null) return NotFoundResponse("No chat snapshot for this report");
        await AdminActionLog.AuditAsync(http, db, AdminAuditActions.ReportSnapshotRead, AdminAuditActions.TargetReport, id, null, ct);
        return OkResponse(dto);
    }

    // POST /admin/trips/{id}/hide {reason}. 404 for no such outing (or a tombstone); a repeat answers 204 and changes nothing.
    public static Task<IResult> Hide(Guid id, OutingHideRequest request, HttpContext http, ApplicationDbContext db, OutingHideService hides, CancellationToken ct)
        => ApplyAsync(id, request, http, db, hides, hidden: true, ct);

    public static Task<IResult> Unhide(Guid id, OutingHideRequest request, HttpContext http, ApplicationDbContext db, OutingHideService hides, CancellationToken ct)
        => ApplyAsync(id, request, http, db, hides, hidden: false, ct);

    private static async Task<IResult> ApplyAsync(
        Guid id, OutingHideRequest request, HttpContext http, ApplicationDbContext db, OutingHideService hides, bool hidden, CancellationToken ct)
    {
        if (!IsValidReason(request.Reason)) return BadRequestResponse("A reason of 3 to 200 characters is required", "InvalidReason");
        var action = hidden ? AdminAuditActions.OutingHide : AdminAuditActions.OutingUnhide;
        Task Audit(CancellationToken c) => AdminActionLog.AuditAsync(http, db, action, AdminAuditActions.TargetTrip, id, request.Reason, c);
        var outcome = hidden ? await hides.HideAsync(id, Audit, ct) : await hides.UnhideAsync(id, Audit, ct);
        return outcome.Found ? NoContentResponse() : BuddyHttp.TripNotFound();
    }

    public static bool IsValidReason(string? reason)
        => reason?.Trim() is { Length: >= AdminAuditActions.ReasonMin and <= AdminAuditActions.ReasonMax };

    public static async Task<IResult> SetIdentity(
        Guid id, AdminIdentityRequest request, IValidator<AdminIdentityRequest> validator, ClaimsPrincipal principal, HttpContext http,
        ApplicationDbContext db, SocialProfileService profiles, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return SocialHttp.Invalid(validation);
        var result = await profiles.AdminSetIdentityAsync(AdminId(principal), id, request,
            c => AdminActionLog.AuditAsync(http, db, AdminAuditActions.IdentityChange, AdminAuditActions.TargetUser, id, request.Reason, c), ct);
        if (!result.Ok && result.ErrorType == SocialErrorTypes.ProfileRequired) return NotFoundResponse("This user has no social profile");
        return SocialHttp.From(result);
    }

    public static readonly string FeedbackPageSql = """
        SELECT f."Id", f."UserId", COALESCE(u."Name", '') AS "Name", f."Text", f."AppVersion", f."CreatedAt"
        FROM "UserFeedback" f LEFT JOIN "Users" u ON u."Id" = f."UserId"
        WHERE (f."CreatedAt", f."Id") < (@at, @id)
        ORDER BY f."CreatedAt" DESC, f."Id" DESC LIMIT @take
        """;

    public static readonly DateTime NewestAt = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);
    public static readonly Guid NewestId = new("ffffffff-ffff-ffff-ffff-ffffffffffff");

    public const string FeedbackClearSql = """DELETE FROM "UserFeedback" """;

    // DELETE /admin/feedback: every row, for good, with its audit row. Users.LastFeedbackAt stays, so the weekly rule holds.
    public static async Task<IResult> ClearFeedback(HttpContext http, ApplicationDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var deleted = await db.Database.ExecuteSqlRawAsync(FeedbackClearSql, ct);
        await AdminActionLog.AuditAsync(http, db, AdminAuditActions.FeedbackClear, AdminAuditActions.TargetFeedback, null, null, ct);
        await tx.CommitAsync(ct);
        return OkResponse(new { deleted });
    }

    // GET /admin/feedback?cursor&limit: one keyset read (ix_userfeedback_created), newest first.
    public static async Task<IResult> Feedback(ApplicationDbContext db, CancellationToken ct, string? cursor = null, int? limit = null)
    {
        if (limit is < 1 or > OutingLimits.PageMax) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = "limit" });
        var take = limit ?? OutingLimits.PageDefault;
        var at = NewestAt;
        var after = NewestId;
        var depth = 1;
        if (!string.IsNullOrEmpty(cursor) && !KeysetCursor.TryRead(cursor, out at, out after, out depth)) return BuddyHttp.BadCursor();
        return OkResponse(await FeedbackPageAsync(db, at, after, depth, take, ct));
    }

    public static async Task<PageDto<AdminFeedbackRowDto>> FeedbackPageAsync(
        ApplicationDbContext db, DateTime at, Guid after, int depth, int take, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<AdminFeedbackRowDto>(FeedbackPageSql,
            new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(at, DateTimeKind.Utc) },
            new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = after },
            new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take + 1 }).ToListAsync(ct);
        var page = rows.Take(take).Select(r => { r.CreatedAt = DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc); return r; }).ToList();
        var next = rows.Count > take ? KeysetCursor.Sign(page[^1].CreatedAt, page[^1].Id, depth + 1) : null;
        return new PageDto<AdminFeedbackRowDto> { Items = page, NextCursor = next };
    }

    private static Guid AdminId(ClaimsPrincipal principal) => UsersHandlers.TryGetUserId(principal, out var id) ? id : Guid.Empty;
}

// POST /admin/trips/{id}/hide and /unhide body.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class OutingHideRequest
{
    public string? Reason { get; set; }
}
