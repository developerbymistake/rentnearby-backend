using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

// Plans on a spot, own outings in the lists, joined-then-new trending, the days window, the waiting count.
public class DiscoveryTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 6, 0, 0, DateTimeKind.Utc);

    private static TripFeedHandlers.ParsedFeed Parse(string? kind = "all", long? city = null, string? sort = null, int? days = null, bool? around = null)
        => TripFeedHandlers.Parse(kind, city, null, null, null, null, sort, null, null, null, DateOnly.FromDateTime(Now), around, days);

    [Fact]
    public void Days_is_only_for_the_soonest_list_of_everything()
    {
        Assert.Equal(20, Parse(days: 20).Query!.Days);
        Assert.Equal(60, Parse(sort: "start", days: 60).Query!.Days);
        Assert.Null(Parse().Query!.Days);
        foreach (var bad in new[]
                 {
                     Parse(days: 0), Parse(days: 61), Parse(sort: "popular", days: 20), Parse(city: 210000001, days: 20),
                     Parse(kind: "plan", days: 20), Parse(city: 210000001, around: true, days: 20),
                 })
        {
            Assert.Null(bad.Query);
            Assert.Equal("days", bad.Field);
        }
    }

    [Fact]
    public void Only_a_plan_made_on_a_spot_names_it()
    {
        var spot = OutingFeedReader.SpotOf(OutingKinds.Plan, "spot:abc-1", "Naina Peak")!;
        Assert.Equal(("abc-1", "Naina Peak"), (spot.SpotId, spot.Name));
        Assert.Null(OutingFeedReader.SpotOf(OutingKinds.Event, "city:210000001", "Nainital"));
        Assert.Null(OutingFeedReader.SpotOf(OutingKinds.Plan, null, null));
        Assert.Null(OutingFeedReader.SpotOf(OutingKinds.Plan, "city:1", "Nainital"));
        // Absent on the wire, so an old app sees the card it always saw.
        var json = JsonSerializer.Serialize(new OutingCardDto(), OutingModel.Wire);
        Assert.DoesNotContain("\"spot\"", json);
        Assert.DoesNotContain("waitingRequests", json);
        Assert.DoesNotContain("\"count\"", JsonSerializer.Serialize(new NoticeRowDto(), OutingModel.Wire));
    }

    [Fact]
    public void The_longest_spot_id_fits_the_place_ref()
        => Assert.True(OutingFields.SpotRefPrefix.Length + OutingLimits.SpotIdMax <= OutingLimits.PlaceRefMax);

    // Refused before anything is read.
    [Theory]
    [InlineData("event", "s1")]
    [InlineData("plan", "")]
    [InlineData("plan", "   ")]
    [InlineData("plan", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    public async Task A_spot_on_an_event_or_a_blank_or_long_spot_id_is_refused(string kind, string spotId)
    {
        var service = new OutingService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, NullLogger<OutingService>.Instance, null!);
        var body = OutingServiceKit.Plan(OutingVisibilities.WirePublic);
        body.Kind = kind;
        body.SpotId = spotId;
        var refused = await service.CreateAsync(Guid.NewGuid(), null!, body);
        Assert.Equal(SocialErrorTypes.InvalidPlan, refused.ErrorType);
        Assert.Contains(OutingFields.FieldSpotId, JsonSerializer.Serialize(refused.ErrorData));
    }

    private static string Reader(string name)
        => (string)typeof(OutingReader).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void Only_the_mine_tab_counts_waiting_requests_and_every_list_reads_the_spot()
    {
        foreach (var name in new[] { "MineFirstSql", "MineNextSql" })
        {
            Assert.Contains("AS \"Waiting\"", Reader(name));
            Assert.Contains($"r.\"Status\" = '{JoinRequestStatuses.Waiting}'", Reader(name));
        }
        var columns = Reader("CardColumns");
        Assert.Contains("t.\"PlaceRef\"", columns);
        Assert.Contains("AS \"SpotImage\"", columns);
        Assert.DoesNotContain("AS \"Waiting\"", columns);
    }

    // The spot's own photo covers the card, not the first of the Places.
    [Fact]
    public void The_feed_cover_prefers_the_spot_of_the_plan()
        => Assert.Contains("ORDER BY COALESCE(t.\"PlaceRef\" = 'spot:' || p.\"SpotId\", false) DESC, p.\"Position\"", OutingFeedReader.OverlaySql);
}

// The same on a real database. Needs RENTNEARBY_TEST_DB.
public class DiscoveryIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class Spots : ITripSpotCache
    {
        public Task<CachedCitySpots?> GetAsync(long cityKey, CancellationToken ct = default) => Task.FromResult<CachedCitySpots?>(new CachedCitySpots
        {
            CityKey = cityKey, CityName = "Nainital", Status = TripSpotStatuses.Ready,
            Spots =
            [
                new TripSpotDto { Id = "peak", Name = "Naina Peak", Category = "viewpoint", Latitude = 29.4, Longitude = 79.43,
                    ImageUrl = "https://res.cloudinary.com/demo/image/upload/v1/peak.jpg" },
            ],
        });

        public Task InvalidateAsync(long cityKey) => Task.CompletedTask;
    }

    private static OutingService Service(ApplicationDbContext ctx)
        => OutingServiceKit.Service(ctx, SocialTestSeams.Limits(10, plus: true), new Spots());

    private async Task<List<Guid>> PeopleAsync(ApplicationDbContext ctx, int count)
    {
        var ids = await BuddySeed.UsersAsync(ctx, count);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id); // batch-loop: test seed
        return ids;
    }

    // The row passes ck_trips_plan_dates with a venue, the spot is the first place, and the owner reads it back.
    [IntegrationFact]
    public async Task A_plan_on_a_spot_stores_the_spot_and_adds_it_to_the_places()
    {
        await using var ctx = CreateContext();
        var owner = (await PeopleAsync(ctx, 1))[0];
        var service = Service(ctx);
        var body = OutingServiceKit.Plan(OutingVisibilities.WirePrivate);
        body.SpotId = "peak";

        var made = await service.CreateAsync(owner, (await service.HeadAsync(owner))!, body);

        Assert.True(made.Ok, made.ErrorType);
        Assert.Equal("Naina Peak", made.Value!.Spot!.Name);
        Assert.NotNull(made.Value.CoverUrl);
        var trip = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == made.Value.TripId);
        Assert.Equal(("spot:peak", "Naina Peak", 1), (trip.PlaceRef, trip.PlaceName, trip.PlacesVersion));
        var place = await ctx.TripPlaces.AsNoTracking().SingleAsync(p => p.TripId == trip.Id);
        Assert.Equal(("peak", (short)1), (place.SpotId, place.Position));

        var unknown = OutingServiceKit.Plan(OutingVisibilities.WirePrivate);
        unknown.SpotId = "nowhere";
        Assert.Equal(SocialErrorTypes.InvalidPlan, (await service.CreateAsync(owner, (await service.HeadAsync(owner))!, unknown)).ErrorType);
    }

    [IntegrationFact]
    public async Task My_own_plan_is_in_the_feed_as_my_card()
    {
        var city = FeedKit.NewCity();
        await using var ctx = CreateContext();
        var me = (await PeopleAsync(ctx, 1))[0];
        var mine = await FeedKit.PlanAsync(ctx, me, city);

        var page = (await FeedKit.Reader(Db, ctx).FeedAsync(me, FeedKit.All(city))).Page!;

        var card = Assert.Single(page.Items, c => c.TripId == mine);
        Assert.Equal(OutingMyStates.Owner, card.MyState);
        Assert.False(card.Locked);
        Assert.Null(card.ReadOnly);
    }

    // One statement a page; joined first (most members), then the not-joined newest first, with no repeat across pages.
    [IntegrationFact]
    public async Task Trending_is_joined_then_new_across_pages()
    {
        await using var ctx = CreateContext();
        var ids = await PeopleAsync(ctx, 4);
        var city = FeedKit.NewCity();
        var two = await FeedKit.PlanAsync(ctx, ids[0], city, change: t => t.Seats = 8);
        await BuddySeed.MembersAsync(ctx, two, ids[0], [ids[1], ids[2]]);
        var one = await FeedKit.PlanAsync(ctx, ids[0], city, change: t => t.Seats = 8);
        await BuddySeed.MembersAsync(ctx, one, ids[0], [ids[1]]);
        var older = await FeedKit.PlanAsync(ctx, ids[0], city, change: t => t.CreatedAt = DateTime.UtcNow.AddMinutes(-2));
        var newer = await FeedKit.PlanAsync(ctx, ids[0], city, change: t => t.CreatedAt = DateTime.UtcNow.AddMinutes(-1));
        var mineOnly = new[] { two, one, newer, older };

        var reader = FeedKit.Reader(Db, ctx);
        var seen = new List<Guid>();
        string? cursor = null;
        for (var i = 0; i < 500; i++)
        {
            var parsed = TripFeedHandlers.Parse("all", null, null, null, cursor, 1, FeedSorts.Popular, null, null, null,
                IstTime.TodayIst(DateTime.UtcNow));
            var page = (await reader.FeedAsync(ids[3], parsed.Query!)).Page!;
            seen.AddRange(page.Items.Select(c => c.TripId));
            cursor = page.NextCursor;
            if (cursor is null || mineOnly.All(seen.Contains)) break;
        }

        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(mineOnly, seen.Where(mineOnly.Contains));
    }

    [IntegrationFact]
    public async Task The_days_window_leaves_out_later_and_open_date_plans()
    {
        await using var ctx = CreateContext();
        var me = (await PeopleAsync(ctx, 1))[0];
        var city = FeedKit.NewCity();
        var today = IstTime.TodayIst(DateTime.UtcNow);
        var soon = await FeedKit.PlanAsync(ctx, me, city, change: t => { t.StartDate = today.AddDays(19); t.EndDate = today.AddDays(19); t.EndsAt = DateTime.UtcNow.AddDays(30); });
        var later = await FeedKit.PlanAsync(ctx, me, city, change: t => { t.StartDate = today.AddDays(20); t.EndDate = today.AddDays(20); t.EndsAt = DateTime.UtcNow.AddDays(30); });
        var open = await FeedKit.RoughAsync(ctx, me, city);

        var seen = new List<Guid>();
        var reader = FeedKit.Reader(Db, ctx);
        string? cursor = null;
        for (var i = 0; i < 5000; i++)
        {
            var parsed = TripFeedHandlers.Parse("all", null, null, null, cursor, null, null, null, null, null, today, days: 20);
            var page = (await reader.FeedAsync(me, parsed.Query!)).Page!;
            seen.AddRange(page.Items.Select(c => c.TripId));
            cursor = page.NextCursor;
            if (cursor is null) break;
        }

        Assert.Contains(soon, seen);
        Assert.DoesNotContain(later, seen);
        Assert.DoesNotContain(open, seen);
    }

    // One statement for the mine tab whatever the number of rows.
    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task The_mine_tab_counts_waiting_requests_in_its_one_statement(int plans)
    {
        await using var seed = CreateContext();
        var ids = await PeopleAsync(seed, 3);
        var trips = new List<Guid>();
        for (var i = 0; i < plans; i++) trips.Add(await FeedKit.PlanAsync(seed, ids[0], FeedKit.NewCity())); // batch-loop: test seed
        await OutingSeed.JoinRequestAsync(seed, trips[0], ids[0], ids[1]);
        await OutingSeed.JoinRequestAsync(seed, trips[0], ids[0], ids[2]);

        await using var ctx = Db.CreateCountingContext(out var counter);
        var reader = new OutingReader(ctx, SocialTestSeams.Limits(10), new ConfigurationBuilder().Build(), TimeProvider.System);
        counter.Reset();
        var page = (await reader.MineAsync(ids[0], OutingMineTabs.Mine, null, null, 20))!;

        Assert.Equal(2, page.Items.Single(c => c.TripId == trips[0]).WaitingRequests);
        Assert.All(page.Items.Where(c => c.TripId != trips[0]), c => Assert.Equal(0, c.WaitingRequests));
        Assert.InRange(counter.Count, 1, 2);
    }

    [IntegrationFact]
    public async Task An_edit_that_leaves_no_seat_closes_the_waiting_requests()
    {
        await using var ctx = CreateContext();
        var ids = await PeopleAsync(ctx, 3);
        var trip = await FeedKit.PlanAsync(ctx, ids[0], FeedKit.NewCity(), change: t => t.Seats = 4);
        await BuddySeed.MembersAsync(ctx, trip, ids[0], [ids[1]]);
        var request = await OutingSeed.JoinRequestAsync(ctx, trip, ids[0], ids[2]);
        ctx.ChangeTracker.Clear();
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);

        var edited = await Service(ctx).UpdateAsync(ids[0], trip, new UpdateTripRequest { Version = row.EditVersion, Seats = row.MemberCount });

        Assert.True(edited.Ok, edited.ErrorType);
        Assert.Equal(JoinRequestStatuses.Closed,
            await ctx.Set<TripJoinRequest>().AsNoTracking().Where(r => r.Id == request).Select(r => r.Status).SingleAsync());
    }
}

// Static statements are built in declaration order: a fragment declared after its user would be silently empty.
public class DiscoveryStatementTests
{
    private static string Reader(string name)
        => (string)typeof(OutingReader).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void Every_statement_with_the_waiting_count_carries_its_subquery()
    {
        foreach (var name in new[] { "PageSql", "MineFirstSql", "MineNextSql" })
            Assert.Contains("FROM \"TripJoinRequests\" r", Reader(name));
    }
}

// A most-members cursor with 0 members is a position in the not-joined part; the route accepts it.
public class DiscoveryCursorTests
{
    [Fact]
    public void A_zero_member_cursor_is_read_back()
    {
        var id = Guid.NewGuid();
        var at = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        var cursor = RentNearBy.Core.Models.KeysetCursor.SignList(OutingFeedKeys.PopularList(null), 0, at.Ticks, id, 2);
        var parsed = TripFeedHandlers.Parse("all", null, null, null, cursor, null, FeedSorts.Popular, null, null, null, new DateOnly(2026, 12, 5));
        Assert.False(parsed.BadCursor);
        Assert.NotNull(parsed.Query!.Cursor);
        Assert.Equal((0, id, at), ((int)parsed.Query.Cursor!.Members!.Value, parsed.Query.Cursor.Id, parsed.Query.Cursor.At));
    }
}

// SqlQueryRaw needs a column for every property of its row type; each list statement is checked against its row.
public class DiscoveryColumnTests
{
    private static string Sql(Type owner, string name)
        => (string)owner.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static void HasColumns(Type row, string sql, string name)
    {
        var missing = row.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite)
            .Select(p => p.Name).Where(p => !sql.Contains($"\"{p}\"", StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, $"{name} lacks {string.Join(", ", missing)}");
    }

    [Theory]
    [InlineData("MineFirstSql", typeof(OutingMineRow))]
    [InlineData("MineNextSql", typeof(OutingMineRow))]
    [InlineData("JoinedFirstSql", typeof(OutingCardRow))]
    [InlineData("JoinedNextSql", typeof(OutingCardRow))]
    [InlineData("PastFirstSql", typeof(OutingCardRow))]
    [InlineData("PastNextSql", typeof(OutingCardRow))]
    [InlineData("RequestedFirstSql", typeof(OutingCardRow))]
    [InlineData("RequestedNextSql", typeof(OutingCardRow))]
    [InlineData("LockedSql", typeof(OutingCardRow))]
    [InlineData("CardsByIdSql", typeof(OutingCardRow))]
    [InlineData("PageSql", typeof(OutingPageRow))]
    public void Every_list_statement_has_every_column_of_its_row(string name, Type row) => HasColumns(row, Sql(typeof(OutingReader), name), name);

    [Fact]
    public void The_overlay_has_every_column_of_its_row()
        => HasColumns(typeof(OutingFeedReader).GetNestedType("OverlayRow")!, OutingFeedReader.OverlaySql, "OverlaySql");
}
