using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// "N active plans" per city. The shared part is ONE index-only GROUP BY over the live public PLANS (ix_trips_feed_city_plans),
// stored as [{k, n}] under pd:top (300 s, stale 900 s); EVERY city with a plan is kept (the see-all pages through all of
// them). Names, states and covers are joined from the in-process city catalog; the joined list is kept while the counts text
// and the catalog version are unchanged (a changed catalog drops a city that left it at once), at most MemoAge so a cover
// filled later shows up. The viewer's own plans: one statement on ix_trips_owner_active.
public sealed class DestinationCounts(
    ApplicationDbContext db, IServiceScopeFactory scopes, OutingFeedCache cache, ITripCityCatalog catalog, OutingMetrics metrics) : IDestinationCounts
{
    public static readonly TimeSpan MemoAge = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // A literal 'P' and the LivePublic predicate prove the partial filter of ix_trips_feed_city_plans; EndsAt is INCLUDEd.
    public static readonly string TopSql = $"""
        SELECT t."CityKey" AS "K", count(*)::int AS "N" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic("t")}
        GROUP BY t."CityKey"
        """;

    public static readonly string OwnSql = $"""
        SELECT t."CityKey" AS "K", count(*)::int AS "N" FROM "Trips" t
        WHERE t."OwnerUserId" = @me AND t."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic("t")}
        GROUP BY t."CityKey"
        """;

    public async Task<IReadOnlyList<DestinationDto>> TopAsync(CancellationToken ct = default)
    {
        var json = await cache.GetTextAsync(OutingFeedKeys.DestinationsTop, OutingFeedCache.DestinationsTtl, OutingFeedCache.DestinationsStaleTtl,
            _ => LoadTopJsonAsync(), ct);
        var snapshot = await catalog.GetAsync(ct);
        if (snapshot is null) return [];
        if (cache.DestinationMemo is { } memo && memo.Counts == json && memo.CatalogVersion == snapshot.Version
            && Environment.TickCount64 - memo.BuiltAtMs < (long)MemoAge.TotalMilliseconds)
            return memo.Items;
        var counts = JsonSerializer.Deserialize<List<CityCount>>(json, Json) ?? [];
        var items = new List<DestinationDto>(counts.Count);
        foreach (var count in counts) // batch-loop: one in-process catalog lookup per city with a plan (dictionary reads, no I/O)
        {
            var (available, city) = await catalog.FindAsync(count.K, ct);
            if (!available) return [];
            if (city is null || count.N < 1) continue;
            items.Add(new DestinationDto
            {
                CityKey = city.CityKey, Name = city.Name, State = string.IsNullOrEmpty(city.StateName) ? null : city.StateName,
                ImageUrl = city.ImageUrl, CoverUrl = city.CoverUrl, ActivePlans = count.N,
            });
        }
        var ordered = Order(items, items.Count);
        cache.DestinationMemo = new DestinationMemo(json, snapshot.Version, Environment.TickCount64, ordered);
        return ordered;
    }

    public async Task<IReadOnlyDictionary<long, int>> OwnAsync(Guid me, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<CityCount>(OwnSql, new NpgsqlParameter("me", NpgsqlDbType.Uuid) { Value = me }).ToListAsync(ct);
        return rows.ToDictionary(r => r.K, r => r.N);
    }

    public static IReadOnlyList<DestinationDto> Order(IEnumerable<DestinationDto> items, int limit)
        => items.OrderByDescending(d => d.ActivePlans).ThenBy(d => d.Name, StringComparer.Ordinal).ThenBy(d => d.CityKey).Take(limit).ToList();

    // Shared by every waiting reader: its own context, never cancelled by the request that started it. No rows = "[]" (an
    // empty text is never stored).
    private async Task<string> LoadTopJsonAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        var pageDb = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await pageDb.Database.SqlQueryRaw<CityCount>(TopSql)
            .ToListAsync(CancellationToken.None);
        metrics.PageQuery();
        return JsonSerializer.Serialize(rows, Json);
    }

    public sealed class CityCount
    {
        public long K { get; set; }
        public int N { get; set; }
    }
}
