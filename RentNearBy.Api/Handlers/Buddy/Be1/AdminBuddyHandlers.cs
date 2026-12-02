using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Buddy.Be1;

// PUT /admin/users/{id}/social-hold (AdminOnly): the one hold column, a reason always, the audit row in the same transaction.
public static class AdminBuddyHandlers
{
    public static async Task<IResult> SetHold(
        Guid id, SocialHoldRequest request, UserReportService reports, ApplicationDbContext db, HttpContext http, CancellationToken ct)
    {
        var until = request.Until?.ToUniversalTime();
        if (!FriendRules.IsValidHold(until, DateTime.UtcNow)) return BadRequestResponse("Pick a date within the next 365 days");
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length < AdminAuditActions.ReasonMin) return BadRequestResponse("Give a reason.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var hold = await reports.SetHoldAsync(id, until, ct);
        if (hold is null) return NotFoundResponse("User not found");
        await AdminActionLog.AuditAsync(http, db, AdminAuditActions.SocialHold, AdminAuditActions.TargetUser, id, reason, ct);
        await tx.CommitAsync(ct);
        return OkResponse(hold);
    }
}
