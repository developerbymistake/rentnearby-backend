using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// IOutingSeats: the ONLY writer of Trips.MemberCount (it stamps Trips.UpdatedAt: the sync ChangedAt reads it, and the join / leave system line only raises LastSeq). The conditional UPDATE is the seat check, and ck_trips_members backs it.
public sealed class OutingSeats(ApplicationDbContext db) : IOutingSeats
{
    internal static readonly string TakeSql = $"""
        UPDATE "Trips" t SET "MemberCount" = t."MemberCount" + 1, "UpdatedAt" = now()
        WHERE t."Id" = @trip AND {OutingSql.Writable("t")} AND t."MemberCount" < t."Seats"
        RETURNING t."MemberCount"::int AS "Value"
        """;

    internal const string GiveBackSql = """
        UPDATE "Trips" t SET "MemberCount" = t."MemberCount" - 1, "UpdatedAt" = now()
        WHERE t."Id" = @trip AND t."MemberCount" > 0
        RETURNING t."MemberCount"::int AS "Value"
        """;

    internal const string GiveBackEachSql = """
        UPDATE "Trips" t SET "MemberCount" = t."MemberCount" - 1, "UpdatedAt" = now()
        WHERE t."Id" = ANY(@trips) AND t."MemberCount" > 0
        """;

    public Task<int?> TakeAsync(Guid tripId, CancellationToken ct = default) => RunAsync(TakeSql, tripId, ct);

    public Task<int?> GiveBackAsync(Guid tripId, CancellationToken ct = default) => RunAsync(GiveBackSql, tripId, ct);

    public async Task<int> GiveBackEachAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        NeedTransaction();
        if (tripIds.Count == 0) return 0;
        return await db.Database.ExecuteSqlRawAsync(GiveBackEachSql, [OutingParams.Uuids("trips", tripIds.Distinct().ToArray())], ct);
    }

    // Same transaction as the TripMembers change, or the count and the rows drift.
    private void NeedTransaction()
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("IOutingSeats needs the caller's open transaction.");
    }

    private async Task<int?> RunAsync(string sql, Guid tripId, CancellationToken ct)
    {
        NeedTransaction();
        var rows = await db.Database.SqlQueryRaw<int>(sql, OutingParams.Uuid("trip", tripId)).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }
}
