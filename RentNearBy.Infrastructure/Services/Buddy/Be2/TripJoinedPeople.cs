using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Buddy.Be2;

// Count = joined members (owner not counted); People = the first three of them by join time.
public sealed record TripJoinedPeopleSet(int Count, List<TravellerChipDto> People)
{
    public static readonly TripJoinedPeopleSet None = new(0, []);
}

// Trip list cards (My plans, Joined): the joined members of a whole page in one grouped statement.
public static class TripJoinedPeople
{
    public const int ChipMax = 3;

    internal static readonly string PageSql = $"""
        SELECT x."TripId", x."UserId", x."Name", x."PhotoUrl", x."Total"
        FROM (
          SELECT m."TripId", m."UserId", COALESCE(u."Name", '') AS "Name", u."ProfilePhotoUrl" AS "PhotoUrl",
                 count(*) OVER (PARTITION BY m."TripId")::int AS "Total",
                 row_number() OVER (PARTITION BY m."TripId" ORDER BY m."JoinedAt", m."UserId") AS rn
          FROM "TripMembers" m LEFT JOIN "Users" u ON u."Id" = m."UserId"
          WHERE m."TripId" = ANY(@trips) AND m."Status" = '{TripMemberStatuses.Joined}'
        ) x
        WHERE x.rn <= {ChipMax}
        ORDER BY x."TripId", x.rn
        """;

    public static async Task<IReadOnlyDictionary<Guid, TripJoinedPeopleSet>> ReadAsync(
        ApplicationDbContext db, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        if (tripIds.Count == 0) return new Dictionary<Guid, TripJoinedPeopleSet>();
        var rows = await db.Database.SqlQueryRaw<Row>(PageSql,
            new NpgsqlParameter("trips", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = tripIds.Distinct().ToArray() }).ToListAsync(ct);
        return Group(rows);
    }

    public static Dictionary<Guid, TripJoinedPeopleSet> Group(IEnumerable<Row> rows)
        => rows.GroupBy(r => r.TripId).ToDictionary(g => g.Key, g => new TripJoinedPeopleSet(
            g.First().Total,
            g.Take(ChipMax).Select(r => new TravellerChipDto
            {
                UserId = r.UserId, Name = r.Name, Initial = MoneyPeople.Initial(r.Name),
                PhotoUrl = CloudinaryThumb.Apply(r.PhotoUrl, CloudinaryThumb.PersonFace),
            }).ToList()));

    public sealed class Row
    {
        public Guid TripId { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int Total { get; set; }
    }
}
