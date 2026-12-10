using System.Security.Claims;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.PhotoSafety;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// The unsafe photo check for the admin app: on/off and threshold (stored, audited), model state, today's counts.
public static class AdminPhotoSafetyHandlers
{
    public const string UpsertSql = """
        INSERT INTO "PhotoSafetySettings" ("Id", "Enabled", "Threshold", "UpdatedByAdminId", "UpdatedAt", "Reason")
        VALUES (@id, @enabled, @threshold, @admin, now(), @reason)
        ON CONFLICT ("Id") DO UPDATE SET "Enabled" = EXCLUDED."Enabled", "Threshold" = EXCLUDED."Threshold",
            "UpdatedByAdminId" = EXCLUDED."UpdatedByAdminId", "UpdatedAt" = EXCLUDED."UpdatedAt", "Reason" = EXCLUDED."Reason"
        """;

    public static async Task<IResult> Get(ApplicationDbContext db, IPhotoSafetyCheck check, CancellationToken ct)
    {
        var row = await db.PhotoSafetySettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == PhotoSafetySetting.SingletonId, ct);
        var today = IstTime.TodayIst(DateTime.UtcNow);
        var day = await db.PhotoSafetyDays.AsNoTracking().FirstOrDefaultAsync(d => d.Day == today, ct);
        return OkResponse(ToDto(row, day, check.State()));
    }

    // checkState is IPhotoSafetyCheck.State(): "off" (no model folder), "ready" or "not_ready".
    public static object ToDto(PhotoSafetySetting? row, PhotoSafetyDay? day, string checkState)
    {
        var enabled = row?.Enabled ?? PhotoSafetyRules.DefaultEnabled;
        var configured = checkState != "off";
        return new
        {
            enabled,
            threshold = row?.Threshold ?? PhotoSafetyRules.DefaultThreshold,
            minThreshold = PhotoSafetyRules.MinThreshold,
            maxThreshold = PhotoSafetyRules.MaxThreshold,
            defaultThreshold = PhotoSafetyRules.DefaultThreshold,
            modelState = configured ? checkState : "not_configured",
            // True = uploads are being checked (or, with a model that is not ready, refused until it is).
            active = enabled && configured,
            checkedToday = day?.Checked ?? 0,
            refusedToday = day?.Refused ?? 0,
            updatedByAdminId = row?.UpdatedByAdminId,
            updatedAt = row?.UpdatedAt,
            reason = row?.Reason,
        };
    }

    // The setting and its audit row commit together.
    public static async Task<IResult> Update(
        UpdatePhotoSafetyRequest request, IValidator<UpdatePhotoSafetyRequest> validator, ClaimsPrincipal principal,
        ApplicationDbContext db, IPhotoSafetyStore store, IPhotoSafetyCheck check, HttpContext http)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var ct = http.RequestAborted;
        var adminId = AdminActionLog.AdminId(principal);
        var enabled = request.Enabled!.Value;
        var threshold = request.Threshold!.Value;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync(UpsertSql,
            [
                new NpgsqlParameter("id", NpgsqlDbType.Integer) { Value = PhotoSafetySetting.SingletonId },
                new NpgsqlParameter("enabled", NpgsqlDbType.Boolean) { Value = enabled },
                new NpgsqlParameter("threshold", NpgsqlDbType.Double) { Value = threshold },
                new NpgsqlParameter("admin", NpgsqlDbType.Uuid) { Value = (object?)adminId ?? DBNull.Value },
                new NpgsqlParameter("reason", NpgsqlDbType.Varchar) { Value = (object?)request.Reason ?? DBNull.Value },
            ], ct);
            await AdminActionLog.AuditAsync(http, db, AdminAuditActions.PhotoSafetySetting, AdminAuditActions.TargetPhotoSafety, null,
                AuditText(enabled, threshold), ct);
            await tx.CommitAsync(ct);
        }
        store.Invalidate();
        return await Get(db, check, ct);
    }

    public static string AuditText(bool enabled, double threshold)
        => FormattableString.Invariant($"enabled={(enabled ? "on" : "off")} threshold={threshold}");
}
