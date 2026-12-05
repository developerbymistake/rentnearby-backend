using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;

namespace RentNearBy.Tests.Integration.Outings;

// EXPLAIN (ANALYZE, BUFFERS) of the new feed statements on the large seed of ScaleFeedQueryPlanTests (default 1,000,000 Trips rows,
// RNB_SCALE_FEED_ROWS; its newest 5,000 rows have ended): each shape uses its named index (EXPLORE_ARCH 4.9), no Seq Scan on Trips,
// under 200 buffers per page; destination counts are an Index Only Scan; FeedAt is never null for a feed row. A slice of the seed
// gets members (popular) and a test district (district events) once, then is kept. Needs RENTNEARBY_TEST_DB.
public class ExploreFeedQueryPlanTests(TestDatabase db, ITestOutputHelper output) : IntegrationTestBase(db)
{
    private const long CityBase = ScaleFeedQueryPlanTests.CityBase;
    private const int SliceCities = 50;
    private static readonly Guid ScaleDistrict = new("5ca1e000-0000-4000-8000-00000000d157");

    private static string Sql(string field)
        => (string)typeof(OutingFeedReader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private async Task<ApplicationDbContext> SeededAsync()
    {
        var ctx = CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(20));
        await ScaleFeedQueryPlanTests.SeedAsync(ctx, ScaleSupport.Env(ScaleFeedQueryPlanTests.RowsVar, 1_000_000));
        if (!await ctx.Set<District>().AnyAsync(d => d.Id == ScaleDistrict))
        {
            ctx.Set<District>().Add(new District { Id = ScaleDistrict, Name = "Scale district", StateName = "Scale", IsActive = true, CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }
        var range = $"t.\"CityKey\" >= {CityBase} AND t.\"CityKey\" < {CityBase + SliceCities}";
        var events = $"""
            UPDATE "Trips" t SET "DistrictId" = '{ScaleDistrict}'
            WHERE {range} AND t."Kind" = 'E' AND t."DistrictId" IS NULL
            """;
        var members = $"""
            UPDATE "Trips" t SET "MemberCount" = 1 + (abs(hashtext(t."Id"::text)) % 3)
            WHERE {range} AND t."MemberCount" = 0 AND t."Seats" >= 4 AND t."State" = 'A'
            """;
        var touched = await ctx.Database.ExecuteSqlRawAsync(events);
        touched += await ctx.Database.ExecuteSqlRawAsync(members);
        if (touched > 0) await ctx.Database.ExecuteSqlRawAsync("""VACUUM (ANALYZE) "Trips" """);
        return ctx;
    }

    private static string At(DateTime utc) => $"'{utc:yyyy-MM-ddTHH:mm:ss}Z'::timestamptz";

    private static Dictionary<string, string> Args(bool allEvents, Guid? eventDistrict = null)
    {
        var today = IstTime.TodayIst(DateTime.UtcNow);
        return new Dictionary<string, string>
        {
            ["@at"] = At(IstTime.IstMidnightUtc(today)), ["@id"] = "'00000000-0000-0000-0000-000000000000'::uuid", ["@take"] = "21",
            ["@who"] = "NULL", ["@city"] = (CityBase + 7).ToString(CultureInfo.InvariantCulture),
            ["@allEvents"] = allEvents ? "true" : "false", ["@eventDistrict"] = eventDistrict is { } d ? $"'{d}'::uuid" : "NULL::uuid",
            ["@district"] = $"'{ScaleDistrict}'::uuid",
            ["@from"] = $"'{today.AddDays(5):yyyy-MM-dd}'::date", ["@to"] = $"'{today.AddDays(20):yyyy-MM-dd}'::date",
            ["@fromAt"] = At(IstTime.IstMidnightUtc(today.AddDays(5))), ["@toAt"] = At(IstTime.IstMidnightUtc(today.AddDays(21))),
        };
    }

    private async Task<string> PlanAsync(ApplicationDbContext ctx, string field, Dictionary<string, string> args)
    {
        var plan = await ScaleSupport.ExplainAnalyzeAsync(ctx, ScaleFeedQueryPlanTests.Bind(Sql(field), args));
        output.WriteLine($"{field}:\n{plan}");
        return plan;
    }

    [IntegrationFact]
    public async Task Each_new_shape_uses_its_index_without_a_seq_scan_and_under_the_buffer_budget()
    {
        await using var ctx = await SeededAsync();
        var oldest = new Dictionary<string, string>(Args(false)) { ["@at"] = "'0001-01-01T00:00:00Z'::timestamptz" };
        var cases = new (string Field, string Index, Dictionary<string, string> Args)[]
        {
            ("AllByStartSql", "ix_trips_feed_at", Args(true)),
            ("AllByStartSql", "ix_trips_feed_at", Args(false, ScaleDistrict)),
            ("AllPopularSql", "ix_trips_feed_popular", Args(true)),
            ("AllPopularSql", "ix_trips_feed_popular", Args(false)),
            ("AllPopularSql", "ix_trips_feed_new", Args(false)),
            ("AllPopularNewSql", "ix_trips_feed_new", new(Args(true)) { ["@at"] = At(DateTime.UtcNow) }),
            ("AllByStartWithinSql", "ix_trips_feed_at", new(Args(true)) { ["@until"] = At(IstTime.IstMidnightUtc(IstTime.TodayIst(DateTime.UtcNow).AddDays(20))) }),
            ("AllCitySql", "ix_trips_feed_city_at", new(oldest) { ["@allEvents"] = "true" }),
            ("AllCitySql", "ix_trips_feed_city_at", oldest),
            ("AllCityDatesSql", "ix_trips_feed_city_at", new(oldest) { ["@allEvents"] = "true" }),
            ("EventsDistrictSql", "ix_trips_feed_district_events", oldest),
            ("EventsNewestDistrictSql", "ix_trips_feed_district_new_events", new(Args(false)) { ["@at"] = At(DateTime.UtcNow.AddDays(1)) }),
        };
        foreach (var (field, index, args) in cases)
        {
            var plan = await PlanAsync(ctx, field, args);
            Assert.Contains(index, plan);
            Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
            Assert.InRange(ScaleFeedQueryPlanTests.TopBuffers(plan), 0, ScaleFeedQueryPlanTests.BufferBudget);
        }
    }

    // Later popular pages and "Near <City>" with 40 cities.
    [IntegrationFact]
    public async Task The_popular_after_and_around_statements_use_their_indexes_without_a_seq_scan()
    {
        await using var ctx = await SeededAsync();
        var keys = "ARRAY[" + string.Join(',', Enumerable.Range(0, 40).Select(i => CityBase + i)) + "]::bigint[]";
        var oldest = "'0001-01-01T00:00:00Z'::timestamptz";
        var cases = new (string Field, string Index, Dictionary<string, string> Args)[]
        {
            ("AllPopularAfterSql", "ix_trips_feed_popular", new(Args(true)) { ["@m"] = "2::smallint" }),
            ("AllPopularAfterSql", "ix_trips_feed_popular", new(Args(false)) { ["@m"] = "1::smallint" }),
            ("AllKeysSql", "ix_trips_feed_city_at", new(Args(false)) { ["@at"] = oldest, ["@keys"] = keys, ["@eventKeys"] = "'{}'::bigint[]" }),
            ("AllKeysSql", "ix_trips_feed_city_at", new(Args(true)) { ["@at"] = oldest, ["@keys"] = keys, ["@eventKeys"] = keys }),
            ("AllKeysDatesSql", "ix_trips_feed_city_at", new(Args(true)) { ["@at"] = oldest, ["@keys"] = keys, ["@eventKeys"] = keys }),
        };
        foreach (var (field, index, args) in cases)
        {
            var plan = await PlanAsync(ctx, field, args);
            Assert.Contains(index, plan);
            Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
        }
    }

    // The seed's newest rows ended; the events among them are the soonest by FeedAt, so the first soonest page starts right
    // after them and must skip them inside the index (EndsAt is INCLUDEd).
    [IntegrationFact]
    public async Task The_soonest_page_right_after_the_ended_rows_stays_under_the_buffer_budget()
    {
        await using var ctx = await SeededAsync();
        var plan = await PlanAsync(ctx, "AllByStartSql",
            new Dictionary<string, string>(Args(true)) { ["@at"] = "'0001-01-01T00:00:00Z'::timestamptz" });
        Assert.Contains("ix_trips_feed_at", plan);
        Assert.InRange(ScaleFeedQueryPlanTests.TopBuffers(plan), 0, ScaleFeedQueryPlanTests.BufferBudget);
    }

    // The viewer's own statement of every list: friends, own and joined rows are reached by their owner or member keys.
    [IntegrationFact]
    public async Task The_personal_statements_never_scan_trips()
    {
        await using var ctx = await SeededAsync();
        var viewer = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var owners = await ctx.Database.SqlQueryRaw<Guid>(
            $"""SELECT DISTINCT t."OwnerUserId" AS "Value" FROM "Trips" t WHERE t."CityKey" = {CityBase + 7} LIMIT 10""").ToListAsync();
        await FriendSeed.FriendsAsync(ctx, viewer, owners);

        var keys = $"ARRAY[{CityBase + 7},{CityBase + 8}]::bigint[]";
        var args = new Dictionary<string, string>(Args(false, ScaleDistrict))
        {
            ["@me"] = $"'{viewer}'::uuid", ["@m"] = "NULL::smallint", ["@keys"] = keys, ["@eventKeys"] = keys,
            ["@until"] = At(DateTime.UtcNow.AddDays(20)),
        };
        var newest = new Dictionary<string, string>(args) { ["@at"] = At(DateTime.UtcNow.AddDays(1)) };
        var shapes = new (FeedShape Shape, bool Dates, int? Days, Dictionary<string, string> Args)[]
        {
            (FeedShape.PlansAll, false, null, newest), (FeedShape.EventsNewest, false, null, newest),
            (FeedShape.EventsDistrict, false, null, args), (FeedShape.AllByStart, false, null, args),
            (FeedShape.AllByStart, false, 7, args), (FeedShape.AllPopular, false, null, args),
            (FeedShape.AllCity, false, null, args), (FeedShape.AllCity, true, null, args),
            (FeedShape.AllAround, false, null, args), (FeedShape.AllAround, true, null, args),
        };
        foreach (var (shape, dates, days, bound) in shapes)
        {
            var spec = new FeedPageSpec(shape, "plan", null, [], null, From: dates ? default(DateOnly) : null,
                To: dates ? default(DateOnly) : null, Days: days);
            var sql = OutingFeedReader.PersonalSql(spec);
            var plan = await ScaleSupport.ExplainAnalyzeAsync(ctx, ScaleFeedQueryPlanTests.Bind(sql, bound));
            output.WriteLine($"{shape}:\n{plan}");
            Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
        }
    }

    [IntegrationFact]
    public async Task Destination_counts_are_an_index_only_scan()
    {
        await using var ctx = await SeededAsync();
        var plan = await ScaleSupport.ExplainAnalyzeAsync(ctx, DestinationCounts.TopSql);
        output.WriteLine(plan);
        Assert.Contains("Index Only Scan", plan);
        Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
    }

    [IntegrationFact]
    public async Task Feed_at_is_never_null_for_a_feed_row()
    {
        await using var ctx = await SeededAsync();
        var sql = $"""SELECT count(*)::int AS "Value" FROM "Trips" t WHERE {OutingSql.LivePublic("t")} AND t."FeedAt" IS NULL""";
        var nulls = await ctx.Database.SqlQueryRaw<int>(sql).SingleAsync();
        Assert.Equal(0, nulls);
    }
}
