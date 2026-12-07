using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Integration.Outings;

// EXPLAIN (ANALYZE, BUFFERS) of every feed statement on a large seed (default 1,000,000 Trips rows, RNB_SCALE_FEED_ROWS): the
// named partial index, no Seq Scan on Trips; women-only under 200 buffers; the page right after 5,000 newest rows that ended
// still under 200 buffers; near me with 40 city keys never sorts more than take x keys rows. The seed is cloned from two valid
// template rows (every CHECK holds) and is kept between runs (topped up only). Needs RENTNEARBY_TEST_DB.
public class ScaleFeedQueryPlanTests(TestDatabase db, ITestOutputHelper output) : IntegrationTestBase(db)
{
    public const string RowsVar = "RNB_SCALE_FEED_ROWS";
    public const long CityBase = 880_000_000;
    public const int Cities = 500;
    private const int EndedNewest = 5000;
    public const int BufferBudget = 200;

    private static string Sql(string field)
        => (string)typeof(OutingFeedReader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    // Also the seed of ExploreFeedQueryPlanTests (same rows, topped up only).
    internal static async Task SeedAsync(ApplicationDbContext ctx, int rows)
    {
        var have = await ctx.Trips.CountAsync(t => t.CityKey >= CityBase && t.CityKey < CityBase + Cities);
        if (have >= rows) return;
        var owners = await BuddySeed.UsersAsync(ctx, 200, "Scale");
        var plan = TripBuilder.Plan(owners[0], DateTime.UtcNow).With(t => t.CityKey = CityBase).Build();
        var ev = TripBuilder.Event(owners[0], DateTime.UtcNow).With(t => t.CityKey = CityBase).Build();
        ctx.Trips.AddRange(plan, ev);
        await ctx.SaveChangesAsync();

        var entity = ctx.Model.FindEntityType(typeof(Trip))!;
        var table = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table("Trips", null);
        var columns = entity.GetProperties().Where(p => p.GetComputedColumnSql() is null).Select(p => p.GetColumnName(table)!).ToList();
        var overrides = new Dictionary<string, string>
        {
            ["Id"] = "gen_random_uuid()",
            ["InviteCode"] = "gen_random_uuid()",
            ["OwnerUserId"] = "(@owners::uuid[])[1 + (g % 200)]",
            ["CityKey"] = $"{CityBase} + (g % {Cities})",
            ["CreatedAt"] = "now() - make_interval(secs => g)",
            ["UpdatedAt"] = "now() - make_interval(secs => g)",
            ["Visibility"] = "CASE WHEN g % 10 < 8 THEN 'P' WHEN g % 10 = 8 THEN 'F' ELSE 'I' END",
            ["JoinGender"] = "CASE WHEN g % 20 = 0 THEN 'F' WHEN g % 20 = 1 THEN 'M' ELSE 'A' END",
            ["EndsAt"] = $"CASE WHEN g < {EndedNewest} THEN now() - interval '1 minute' ELSE t.\"EndsAt\" END",
            ["EventAt"] = "CASE WHEN t.\"Kind\" = 'E' THEN t.\"EventAt\" + make_interval(mins => g % 10000) ELSE NULL END",
            ["LockedAt"] = "CASE WHEN g % 97 = 0 THEN now() ELSE NULL END",
            ["ClientTripId"] = "NULL",
        };
        var select = string.Join(", ", columns.Select(c => overrides.TryGetValue(c, out var o) ? o : $"t.\"{c}\""));
        var insert = $"""
            INSERT INTO "Trips" ({string.Join(", ", columns.Select(c => $"\"{c}\""))})
            SELECT {select}
            FROM generate_series(@from, @to) g
            JOIN "Trips" t ON t."Id" = CASE WHEN g % 4 = 0 THEN @event ELSE @plan END
            """;
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(20));
        await ctx.Database.ExecuteSqlRawAsync(insert,
            new Npgsql.NpgsqlParameter("owners", owners.ToArray()),
            new Npgsql.NpgsqlParameter("from", have), new Npgsql.NpgsqlParameter("to", rows - 1),
            new Npgsql.NpgsqlParameter("event", ev.Id), new Npgsql.NpgsqlParameter("plan", plan.Id));
        await ctx.Database.ExecuteSqlRawAsync("""VACUUM (ANALYZE) "Trips" """);
    }

    internal static string Bind(string sql, IReadOnlyDictionary<string, string> values)
        => Regex.Replace(sql, "@[A-Za-z]+", m => values.TryGetValue(m.Value, out var v) ? v : m.Value);

    internal static int TopBuffers(string plan)
    {
        var line = plan.Split('\n').FirstOrDefault(l => l.Contains("Buffers:"));
        if (line is null) return 0;
        return Regex.Matches(line, @"=(\d+)").Sum(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    private static readonly Dictionary<string, string> First = new()
    {
        ["@at"] = "'9999-12-31T00:00:00Z'::timestamptz", ["@id"] = "'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid", ["@take"] = "21",
        ["@who"] = "NULL", ["@city"] = $"{CityBase + 7}",
    };

    [IntegrationFact]
    public async Task Feed_statements_use_their_partial_indexes_without_a_seq_scan()
    {
        var rows = ScaleSupport.Env(RowsVar, 1_000_000);
        await using var ctx = CreateContext();
        await SeedAsync(ctx, rows);

        var cases = new (string Field, string Index, Dictionary<string, string> Args)[]
        {
            ("PlansAllSql", "ix_trips_feed_plans", First),
            ("PlansWomenSql", "ix_trips_feed_women", First),
            ("EventsNewestSql", "ix_trips_feed_new_events", First),
            ("PlansCitySql", "ix_trips_feed_city_plans", First),
            ("EventsNewestDistrictSql", "ix_trips_feed_district_new_events",
                new(First) { ["@district"] = "'5ca1e000-0000-4000-8000-00000000d157'::uuid" }),
            ("AllNewestSql", "ix_trips_feed_new_outings",
                new(First) { ["@eventDistrict"] = "'5ca1e000-0000-4000-8000-00000000d157'::uuid" }),
            ("AllNewestSql", "ix_trips_feed_district_new_events",
                new(First) { ["@eventDistrict"] = "'5ca1e000-0000-4000-8000-00000000d157'::uuid" }),
        };
        foreach (var (field, index, args) in cases)
        {
            var plan = await ScaleSupport.ExplainAnalyzeAsync(ctx, Bind(Sql(field), args));
            output.WriteLine($"{field}:\n{plan}");
            Assert.Contains(index, plan);
            Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
        }
    }

    [IntegrationFact]
    public async Task Women_only_and_the_page_after_ended_rows_stay_under_the_buffer_budget()
    {
        var rows = ScaleSupport.Env(RowsVar, 1_000_000);
        await using var ctx = CreateContext();
        await SeedAsync(ctx, rows);
        var women = await ScaleSupport.ExplainAnalyzeAsync(ctx, Bind(Sql("PlansWomenSql"), First));
        output.WriteLine(women);
        Assert.InRange(TopBuffers(women), 0, BufferBudget);

        // The newest EndedNewest rows ended: the first live page must skip them through the index (EndsAt is INCLUDEd).
        var all = await ScaleSupport.ExplainAnalyzeAsync(ctx, Bind(Sql("PlansAllSql"), First));
        output.WriteLine(all);
        Assert.InRange(TopBuffers(all), 0, BufferBudget);
    }

    [IntegrationFact]
    public async Task Near_me_with_forty_keys_sorts_at_most_take_times_keys_rows()
    {
        var rows = ScaleSupport.Env(RowsVar, 1_000_000);
        await using var ctx = CreateContext();
        await SeedAsync(ctx, rows);
        var keys = string.Join(",", Enumerable.Range(0, 40).Select(i => (CityBase + i).ToString(CultureInfo.InvariantCulture)));
        var plan = await ScaleSupport.ExplainAnalyzeAsync(ctx, Bind(Sql("PlansNearSql"), new Dictionary<string, string>(First) { ["@keys"] = $"ARRAY[{keys}]::bigint[]" }));
        output.WriteLine(plan);
        Assert.Contains("ix_trips_feed_city_plans", plan);
        Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
        foreach (Match sort in Regex.Matches(plan, @"Sort .*?rows=(\d+)"))
            Assert.InRange(int.Parse(sort.Groups[1].Value, CultureInfo.InvariantCulture), 0, 21 * 40);
    }
}
