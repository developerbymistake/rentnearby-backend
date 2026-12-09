using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Api.Handlers;

// D-17 / FB-57: one structured line per admin action (ids only, no names, phones, reasons or amounts). The ONE audit writer:
// AuditAsync also inserts the AdminAuditLog row on the caller's context, so it lands in the caller's open transaction
// (hide, unhide, social hold, identity change, snapshot read, failed login).
public static class AdminActionLog
{
    public const string Category = "admin.action";

    public const string InsertAuditSql = """
        INSERT INTO "AdminAuditLog" ("AdminId", "Action", "TargetType", "TargetId", "Reason", "CreatedAt")
        VALUES (@admin, @action, @targetType, @target, @reason, now())
        """;

    public static void Write(HttpContext http, string action, Guid? targetId)
    {
        var adminId = http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(Category);
        logger?.LogInformation("admin.action {Action} {AdminId} {TargetId}", action, adminId, targetId);
    }

    public static Task AuditAsync(
        HttpContext http, ApplicationDbContext db, string action, string targetType, Guid? targetId, string? reason, CancellationToken ct)
    {
        Write(http, action, targetId);
        return InsertAsync(db, AdminId(http.User), action, targetType, targetId, reason, ct);
    }

    // Paths with no admin principal yet (failed login): adminId null when the account is unknown.
    public static Task AuditAsync(
        ApplicationDbContext db, Guid? adminId, string action, string targetType, Guid? targetId, string? reason, CancellationToken ct)
        => InsertAsync(db, adminId, action, targetType, targetId, reason, ct);

    public static Guid? AdminId(ClaimsPrincipal principal)
        => Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : null;

    public static string CleanReason(string? reason)
    {
        var t = (reason ?? string.Empty).Trim();
        if (t.Length <= AdminAuditActions.ReasonMax) return t;
        var cut = char.IsHighSurrogate(t[AdminAuditActions.ReasonMax - 1]) ? AdminAuditActions.ReasonMax - 1 : AdminAuditActions.ReasonMax;
        return t[..cut];
    }

    private static async Task InsertAsync(
        ApplicationDbContext db, Guid? adminId, string action, string targetType, Guid? targetId, string? reason, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(InsertAuditSql,
        [
            new NpgsqlParameter("admin", NpgsqlDbType.Uuid) { Value = (object?)adminId ?? DBNull.Value },
            new NpgsqlParameter("action", NpgsqlDbType.Text) { Value = action },
            new NpgsqlParameter("targetType", NpgsqlDbType.Text) { Value = targetType },
            new NpgsqlParameter("target", NpgsqlDbType.Uuid) { Value = (object?)targetId ?? DBNull.Value },
            new NpgsqlParameter("reason", NpgsqlDbType.Text) { Value = CleanReason(reason) },
        ], ct);
    }
}
