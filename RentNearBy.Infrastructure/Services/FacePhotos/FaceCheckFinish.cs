using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

// Ends a Running attempt without a pass. The worker calls this and nothing else to write AutoRejected or Error.
public static class FaceCheckFinish
{
    public const int ReasonMax = 20;

    public static bool IsRejectState(string state) => state is FaceCheckStates.AutoRejected or FaceCheckStates.Error;

    public static async Task<bool> RejectAsync(ApplicationDbContext db, Guid checkId, string state, string reasonCode, int attempt, CancellationToken ct = default)
    {
        if (!IsRejectState(state)) throw new ArgumentException("Only AutoRejected or Error end a check without a pass.", nameof(state));
        if (string.IsNullOrWhiteSpace(reasonCode) || reasonCode.Length > ReasonMax) throw new ArgumentException("A short reason code is required.", nameof(reasonCode));
        var moved = await db.Database.SqlQueryRaw<int>(FaceCheckSql.FinishRejectedSql,
                new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = checkId },
                new NpgsqlParameter("state", NpgsqlDbType.Varchar) { Value = state },
                new NpgsqlParameter("reason", NpgsqlDbType.Varchar) { Value = reasonCode },
                new NpgsqlParameter("attempt", NpgsqlDbType.Smallint) { Value = (short)attempt })
            .ToListAsync(ct);
        return moved.FirstOrDefault() == 1;
    }
}
