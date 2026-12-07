using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Outings;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Rides.BE_B;

// Bike ride lists on a real PostGIS database (needs RENTNEARBY_TEST_DB; NOT RUN on the build PC): the visibility matrix of a ride
// (friends and private never leak, rule T6), rides in Upcoming and on the destination page for every viewer, Ride Squads by the
// meeting district, and the EXPLAIN of every ride statement and of the Upcoming statements after the ix_trips_feed_at filter change.
public class RideFeedIntegrationTests(TestDatabase db, ITestOutputHelper output) : IntegrationTestBase(db)
{
    private static DateOnly Today => IstTime.TodayIst(DateTime.UtcNow);

    private readonly FeedKit.Districts _districts = new();
    private readonly FeedCacheTests.MemoryStore _store = new();

    private sealed record Place(long City, Guid District, FeedKit.Catalog Catalog);

    private async Task<Place> PlaceAsync()
    {
        var city = FeedKit.NewCity();
        await using var ctx = CreateContext();
        var district = await FeedKit.DistrictRowAsync(ctx);
        _districts.With(city, district);
        return new Place(city, district.Id, new FeedKit.Catalog(new TripCityInfo { CityKey = city, Latitude = 29.38, Longitude = 79.45 }));
    }

    private async Task<Guid> PersonAsync(Place home)
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, SocialGenders.Male, eventCityKey: home.City, ownDistrictId: home.District);
        return id;
    }

    // A ride as OutingService writes it (event-like time, plan-like destination, meeting point, district of the meeting point).
    private async Task<Guid> RideAsync(Guid owner, Place at, string visibility, int inDays = 3, bool meetsInDistrict = true)
    {
        await using var ctx = CreateContext();
        var start = DateTime.UtcNow.AddDays(inDays);
        var day = OutingClock.EventDate(start);
        var trip = TripBuilder.Event(owner, DateTime.UtcNow).Visible(visibility).With(t =>
        {
            t.Kind = OutingKinds.Ride;
            t.Title = "Sunrise ride";
            t.CityKey = at.City;
            t.EventAt = start;
            t.StartDate = day;
            t.EndDate = day;
            t.EndsAt = OutingClock.EndsAtEvent(start);
            t.PlaceName = null;
            t.PlaceDetail = null;
            t.PlaceRef = null;
            t.PlaceLatitude = null;
            t.PlaceLongitude = null;
            t.MeetName = "Tallital Boat Club";
            t.MeetLandmark = "In front of the gate";
            t.MeetLatitude = 29.38;
            t.MeetLongitude = 79.46;
            t.DistrictId = meetsInDistrict ? at.District : null;
        }).Build();
        ctx.Trips.Add(trip);
        await ctx.SaveChangesAsync();
        return trip.Id;
    }

    private async Task<T> ReadAsync<T>(Place at, Func<OutingFeedReader, Task<T>> read)
    {
        await using var ctx = CreateContext();
        return await read(FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4), _store, at.Catalog, districts: _districts));
    }

    private Task<List<Guid>> PageAsync(Place at, Guid viewer, FeedQuery query)
        => ReadAsync(at, async r =>
        {
            var outcome = await r.FeedAsync(viewer, query);
            Assert.True(outcome.Ok, outcome.ErrorType);
            return outcome.Page!.Items.Select(i => i.TripId).ToList();
        });

    private static FeedQuery Rides(long? city = null) => new(OutingKinds.Ride, city, null, false, null, null, OutingLimits.PageMax);

    [IntegrationFact]
    public async Task Friends_and_private_rides_never_leak_and_public_ones_list_for_everyone()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var friend = await PersonAsync(at);
        var stranger = await PersonAsync(at);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var open = await RideAsync(owner, at, OutingVisibilities.Public);
        var friends = await RideAsync(owner, at, OutingVisibilities.Friends);
        var closed = await RideAsync(owner, at, OutingVisibilities.InviteOnly);

        var forStranger = await PageAsync(at, stranger, Rides(at.City));
        Assert.Contains(open, forStranger);
        Assert.DoesNotContain(friends, forStranger);
        Assert.DoesNotContain(closed, forStranger);

        var forFriend = await PageAsync(at, friend, Rides(at.City));
        Assert.Contains(open, forFriend);
        Assert.Contains(friends, forFriend);
        Assert.DoesNotContain(closed, forFriend);

        var forOwner = await PageAsync(at, owner, Rides(at.City));
        Assert.Equal(new[] { open, friends, closed }.OrderBy(x => x), forOwner.Where(id => id == open || id == friends || id == closed).OrderBy(x => x));

        var squads = await ReadAsync(at, async r => (await r.CardsAsync(stranger, await r.RideSquadIdsAsync(stranger, at.District))).Select(c => c.TripId).ToList());
        Assert.Contains(open, squads);
        Assert.DoesNotContain(friends, squads);
        Assert.DoesNotContain(closed, squads);
        // The shared cache never holds a non-public id.
        Assert.DoesNotContain(_store.Values.Values, v => v.Contains(friends.ToString("N"), StringComparison.Ordinal) || v.Contains(closed.ToString(), StringComparison.Ordinal));
    }

    [IntegrationFact]
    public async Task A_ride_is_in_upcoming_within_twenty_days_on_the_city_page_for_a_viewer_without_district_and_never_an_event()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var viewer = await PersonAsync(at);
        var soon = await RideAsync(owner, at, OutingVisibilities.Public, inDays: 2);
        var late = await RideAsync(owner, at, OutingVisibilities.Public, inDays: OutingLimits.UpcomingDays + 3);
        await using (var ctx = CreateContext())
        {
            await FeedKit.EventAsync(ctx, owner, at.City, t => t.DistrictId = at.District);
            await FeedKit.RoughAsync(ctx, owner, at.City);
        }

        var upcoming = await PageAsync(at, viewer, FeedKit.All() with { Limit = OutingLimits.PageMax, Days = OutingLimits.UpcomingDays });
        Assert.Contains(soon, upcoming);
        Assert.DoesNotContain(late, upcoming);
        var rail = await ReadAsync(at, r => r.RailIdsAsync(viewer, FeedSorts.Start, OutingLimits.RailMax));
        Assert.DoesNotContain(rail, id => id == late);

        // A viewer with no own district (event scope none) still sees the rides of a city.
        await using (var ctx = CreateContext())
            await ctx.Database.ExecuteSqlAsync($"UPDATE \"UserProfiles\" SET \"OwnDistrictId\" = NULL WHERE \"UserId\" = {viewer}");
        var city = await PageAsync(at, viewer, FeedKit.All(at.City));
        Assert.Contains(soon, city);
        Assert.Contains(late, city);
        var dated = await PageAsync(at, viewer, FeedKit.All(at.City, from: Today, to: Today.AddDays(5)));
        Assert.Contains(soon, dated);
        Assert.DoesNotContain(late, dated);
    }

    [IntegrationFact]
    public async Task Ride_squads_hold_only_rides_that_meet_in_the_district_soonest_first()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var viewer = await PersonAsync(at);
        var second = await RideAsync(owner, at, OutingVisibilities.Public, inDays: 4);
        var first = await RideAsync(owner, at, OutingVisibilities.Public, inDays: 2);
        var outside = await RideAsync(owner, at, OutingVisibilities.Public, inDays: 1, meetsInDistrict: false);
        var ids = await ReadAsync(at, r => r.RideSquadIdsAsync(viewer, at.District));
        Assert.Equal([first, second], ids.Where(id => id == first || id == second).ToList());
        Assert.DoesNotContain(outside, ids);
        var all = await PageAsync(at, viewer, Rides());
        Assert.Contains(outside, all);
    }

    // ------------------------------------------------------------------ EXPLAIN on the large seed of ScaleFeedQueryPlanTests

    private static readonly Guid ScaleDistrict = new("5ca1e000-0000-4000-8000-00000000d157");

    private static string Sql(string field)
        => (string)typeof(OutingFeedReader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static string At(DateTime utc) => $"'{utc:yyyy-MM-ddTHH:mm:ss}Z'::timestamptz";

    // Half of the seed's events of a city slice become rides that meet in the scale district (the ride check holds: no venue,
    // a meeting point), then the table is analysed once.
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
        var base_ = ScaleFeedQueryPlanTests.CityBase;
        var touched = await ctx.Database.ExecuteSqlRawAsync($"""
            UPDATE "Trips" t SET "Kind" = 'R', "PlaceName" = NULL, "PlaceDetail" = NULL, "PlaceRef" = NULL, "PlaceLatitude" = NULL,
              "PlaceLongitude" = NULL, "MeetName" = 'Gate', "MeetLandmark" = 'Front gate', "MeetLatitude" = 29.38, "MeetLongitude" = 79.46,
              "DistrictId" = '{ScaleDistrict}'
            WHERE t."CityKey" >= {base_} AND t."CityKey" < {base_ + 50} AND t."Kind" = 'E' AND abs(hashtext(t."Id"::text)) % 2 = 0
            """);
        if (touched > 0) await ctx.Database.ExecuteSqlRawAsync("""VACUUM (ANALYZE) "Trips" """);
        return ctx;
    }

    [IntegrationFact]
    public async Task Ride_and_upcoming_statements_use_their_indexes_without_a_seq_scan_and_under_the_buffer_budget()
    {
        await using var ctx = await SeededAsync();
        var today = IstTime.TodayIst(DateTime.UtcNow);
        var args = new Dictionary<string, string>
        {
            ["@at"] = "'0001-01-01T00:00:00Z'::timestamptz", ["@id"] = "'00000000-0000-0000-0000-000000000000'::uuid", ["@take"] = "21",
            ["@who"] = "NULL", ["@city"] = (ScaleFeedQueryPlanTests.CityBase + 7).ToString(CultureInfo.InvariantCulture),
            ["@district"] = $"'{ScaleDistrict}'::uuid",
        };
        var upcoming = new Dictionary<string, string>(args)
        {
            ["@at"] = At(IstTime.IstMidnightUtc(today)), ["@until"] = At(IstTime.IstMidnightUtc(today.AddDays(OutingLimits.UpcomingDays))),
        };
        var cases = new (string Field, string Index, Dictionary<string, string> Args)[]
        {
            ("RidesAllSql", "ix_trips_feed_rides", args),
            ("RidesDistrictSql", "ix_trips_feed_district_rides", args),
            ("RidesCitySql", "ix_trips_feed_city_at", args),
            ("AllByStartSql", "ix_trips_feed_at", upcoming),
            ("AllByStartWithinSql", "ix_trips_feed_at", upcoming),
        };
        foreach (var (field, index, a) in cases)
        {
            var plan = await ScaleSupport.ExplainAnalyzeAsync(ctx, ScaleFeedQueryPlanTests.Bind(Sql(field), a));
            output.WriteLine($"{field}:\n{plan}");
            Assert.Contains(index, plan);
            Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
            Assert.InRange(ScaleFeedQueryPlanTests.TopBuffers(plan), 0, ScaleFeedQueryPlanTests.BufferBudget);
        }
    }
}
