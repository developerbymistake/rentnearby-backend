using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Api.Validators.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Owner.Be4;
using RentNearBy.Infrastructure.Services.Retention.GroupB;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Explore;
using RentNearBy.Tests.Outings.Feed;
using Row = RentNearBy.Infrastructure.Services.Outings.OutingFeedReader.OverlayRow;

namespace RentNearBy.Tests.Rides.BE_B;

// Lane BE-B (SPEC 5.3): bike ride lists, Home "Ride Squads Near You", Upcoming with rides, counts, pushes, reminders, reports.
public class RideFeedTests
{
    private const long City = 210000001;
    private static readonly DateOnly Today = new(2026, 12, 7);
    private static readonly Guid District = new("fdd36ed4-90b2-547c-a735-ba175ca0e511");

    private static string Sql(string field)
        => (string)typeof(OutingFeedReader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static TripFeedHandlers.ParsedFeed P(
        string? kind = "ride", long? city = null, string? who = null, bool? near = null, int? limit = null, string? sort = null,
        string? district = null, string? from = null, string? to = null, bool? around = null, int? days = null)
        => TripFeedHandlers.Parse(kind, city, who, near, null, limit, sort, district, from, to, Today, around, days);

    private static void Field(string expected, TripFeedHandlers.ParsedFeed parsed)
    {
        Assert.Null(parsed.Query);
        Assert.False(parsed.BadCursor);
        Assert.Equal(expected, parsed.Field);
    }

    private static string? Filter(string index) => RentNearBy.Tests.Support.Outings.OutingModel.Index<Trip>(index).GetFilter();

    // ------------------------------------------------------------------ GET /trips/feed?kind=ride parse

    [Fact]
    public void Kind_ride_parses_all_india_or_one_destination_city()
    {
        var all = P().Query!;
        Assert.Equal(OutingKinds.Ride, all.Kind);
        Assert.Null(all.CityKey);
        Assert.False(all.Near);
        var city = P(city: City, who: JoinGenders.Women, sort: FeedSorts.Start, limit: 10).Query!;
        Assert.Equal(City, city.CityKey);
        Assert.Equal(JoinGenders.Women, city.Who);
        Assert.Equal(FeedSorts.Start, city.Sort);
        Assert.Equal(10, city.Limit);
    }

    [Fact]
    public void Kind_ride_refuses_every_member_no_screen_needs()
    {
        Field("sort", P(sort: FeedSorts.New));
        Field("sort", P(sort: FeedSorts.Popular));
        Field("near", P(city: City, near: true));
        Field("near", P(near: true));
        Field("districtId", P(district: District.ToString()));
        Field("around", P(city: City, around: true));
        Field("from", P(city: City, from: "2026-12-10", to: "2026-12-12"));
        Field("days", P(days: 20));
    }

    [Fact]
    public void Plan_event_and_all_parse_as_before()
    {
        Assert.Equal(OutingKinds.Plan, P(kind: null).Query!.Kind);
        Assert.Equal(OutingKinds.Event, P(kind: "event", city: City).Query!.Kind);
        Field("near", P(kind: "all", near: true));
        Assert.True(P(kind: "plan", city: City, near: true).Query!.Near);
    }

    // ------------------------------------------------------------------ shapes, keys, statements, indexes

    [Fact]
    public void Ride_shapes_and_their_shared_page_keys()
    {
        var all = FeedPageSpec.Rides(P().Query!);
        Assert.Equal(FeedShape.RidesAll, all.Shape);
        Assert.Equal("pf2:r:all:x:0", all.Key(OutingKinds.Ride, null, null, OutingLimits.PageDefault));
        var city = FeedPageSpec.Rides(P(city: City, who: JoinGenders.Women).Query!);
        Assert.Equal(FeedShape.RidesCity, city.Shape);
        Assert.Equal(City, city.CityKey);
        Assert.Equal("pf2:r:c210000001:F:0", city.Key(OutingKinds.Ride, JoinGenders.Women, null, OutingLimits.PageDefault));
        var squads = FeedPageSpec.RidesDistrict(District);
        Assert.Equal(FeedShape.RidesDistrict, squads.Shape);
        Assert.Equal(District, squads.DistrictId);
        Assert.Null(squads.Events);
        Assert.Equal($"pf2:r:d{District:N}:x:0", squads.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.Equal(FeedShape.RidesAll, FeedPageSpec.Of(P().Query!, []).Shape);
        foreach (var spec in new[] { all, city, squads })
        {
            Assert.True(OutingFeedReader.Cacheable(spec, 1, OutingLimits.PageDefault));
            Assert.False(OutingFeedReader.Cacheable(spec, OutingLimits.CachedFeedPages + 1, OutingLimits.PageDefault));
            Assert.Equal(FeedOrder.Soonest, OutingFeedReader.OrderOf(spec.Shape));
            Assert.Equal(DateTime.MinValue.Year, OutingFeedReader.FirstAt(spec.Shape, DateTime.UtcNow).Year);
            Assert.Equal(Guid.Empty, OutingFeedReader.FirstId(spec.Shape));
        }
        Assert.StartsWith("pf2:r:", OutingFeedKeys.Page(OutingKinds.Ride, "all", null, null, OutingLimits.PageDefault));
        Assert.StartsWith("pf2:e:", OutingFeedKeys.Page(OutingKinds.Event, "all", null, null, OutingLimits.PageDefault));
        Assert.StartsWith("pf2:p:", OutingFeedKeys.Page(OutingKinds.Plan, "all", null, null, OutingLimits.PageDefault));
    }

    // Every ride statement reads live public rows only, keyset paged, its kind literal written as its partial index filter.
    [Fact]
    public void Ride_statements_are_keyset_live_public_and_match_their_index_filters()
    {
        var feed = OutingSql.FeedIndexFilter;
        Assert.Equal($"\"Kind\" = 'R' AND {feed}", Filter("ix_trips_feed_rides"));
        Assert.Equal($"\"Kind\" = 'R' AND \"DistrictId\" IS NOT NULL AND {feed}", Filter("ix_trips_feed_district_rides"));
        Assert.Equal(feed, Filter("ix_trips_feed_city_at"));

        var all = Sql("RidesAllSql");
        Assert.Contains("t.\"Kind\" = 'R'", all);
        Assert.Contains("(t.\"EventAt\", t.\"Id\") > (@at, @id)", all);
        Assert.Contains("ORDER BY t.\"EventAt\", t.\"Id\" LIMIT @take", all);
        Assert.DoesNotContain("CityKey", all);
        Assert.DoesNotContain("DistrictId", all);

        var city = Sql("RidesCitySql");
        Assert.Contains("t.\"CityKey\" = @city AND t.\"Kind\" = 'R'", city);
        Assert.Contains("(t.\"FeedAt\", t.\"Id\") > (@at, @id)", city);
        Assert.Contains("ORDER BY t.\"FeedAt\", t.\"Id\" LIMIT @take", city);

        var district = Sql("RidesDistrictSql");
        Assert.Contains("t.\"Kind\" = 'R' AND t.\"DistrictId\" = @district AND t.\"DistrictId\" IS NOT NULL", district);
        Assert.Contains("ORDER BY t.\"EventAt\", t.\"Id\" LIMIT @take", district);

        foreach (var sql in new[] { all, city, district })
        {
            Assert.Contains(OutingSql.LivePublic("t"), sql);
            Assert.Contains("(@who::text IS NULL OR t.\"JoinGender\" = @who)", sql);
            Assert.DoesNotContain("OFFSET", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("'E'", sql);
            Assert.DoesNotContain("'P' AND", sql.Replace(OutingSql.LivePublic("t"), string.Empty));
        }
    }

    // Rule T6: the viewer's own rows of a ride list are his own, his friends' friends-only and his invited/joined non-public rides;
    // never a public row of somebody else and never a stranger's friends or private ride (those come only from PersonalCandidates).
    [Fact]
    public void Ride_personal_rows_hold_only_rows_the_viewer_may_see()
    {
        foreach (var spec in new[]
                 {
                     FeedPageSpec.Rides(P().Query!), FeedPageSpec.Rides(P(city: City).Query!), FeedPageSpec.RidesDistrict(District),
                 })
        {
            var mine = OutingFeedReader.PersonalSql(spec);
            Assert.Contains("t.\"Kind\" = 'R'", mine);
            Assert.DoesNotContain("t.\"Kind\" = 'E'", mine);
            Assert.Contains(OutingSql.ListOpen("t"), mine);
            Assert.Contains("t.\"Visibility\" = 'F'", mine);
            Assert.Equal(1, mine.Split("\"Friendships\" pf").Length - 1);
            Assert.DoesNotContain("t.\"Visibility\" <> 'P' OR (", mine);
            Assert.Contains("ORDER BY c.\"FeedAt\", c.\"Id\"", mine);
        }
        Assert.Contains("t.\"CityKey\" = @city", OutingFeedReader.PersonalSql(FeedPageSpec.Rides(P(city: City).Query!)));
        Assert.Contains("t.\"DistrictId\" = @district", OutingFeedReader.PersonalSql(FeedPageSpec.RidesDistrict(District)));
        // Every card passes the overlay list rule again (friends of the owner, member or invitee for a non-public row).
        Assert.Contains(OutingSql.ListVisible("t", "@me"), OutingFeedReader.OverlaySql);
    }

    // Upcoming (rail + see-all) holds plans and rides, never events, never an open-date plan, inside UpcomingDays.
    [Fact]
    public void Upcoming_reads_plans_and_rides_on_ix_trips_feed_at_and_trending_stays_plans_only()
    {
        Assert.Equal($"\"Kind\" <> 'E' AND {OutingSql.FeedIndexFilter}", Filter("ix_trips_feed_at"));
        foreach (var name in new[] { "AllByStartSql", "AllByStartWithinSql" })
        {
            var sql = Sql(name);
            Assert.Contains("t.\"Kind\" <> 'E'", sql);
            Assert.DoesNotContain("t.\"Kind\" = 'P'", sql);
            Assert.DoesNotContain("@allEvents", sql);
        }
        var within = Sql("AllByStartWithinSql");
        Assert.Contains("t.\"FeedAt\" < @until", within);
        Assert.Contains("t.\"DateMode\" IS DISTINCT FROM 'R'", within);
        Assert.Equal(20, OutingLimits.UpcomingDays);
        foreach (var name in new[] { "AllPopularSql", "AllPopularAfterSql", "AllPopularNewSql" })
        {
            Assert.Contains("t.\"Kind\" = 'P'", Sql(name));
            Assert.DoesNotContain("<> 'E'", Sql(name));
        }
        Assert.Contains("t.\"Kind\" <> 'E'", OutingFeedReader.PersonalSql(FeedPageSpec.ByStart(null)));
        var mineWithin = OutingFeedReader.PersonalSql(FeedPageSpec.ByStart(null, OutingLimits.UpcomingDays));
        Assert.Contains("t.\"Kind\" <> 'E'", mineWithin);
        Assert.Contains("t.\"DateMode\" IS DISTINCT FROM 'R'", mineWithin);
        Assert.Contains("t.\"Kind\" = 'P'", OutingFeedReader.PersonalSql(FeedPageSpec.Popular(null)));
        Assert.DoesNotContain("'R'", OutingFeedReader.PersonalSql(FeedPageSpec.Popular(null)));
    }

    // The destination page, "Near <City>" and the date search list rides for every viewer (D7), dated by their one day.
    [Fact]
    public void City_around_and_dated_lists_carry_rides_for_every_viewer()
    {
        foreach (var name in new[] { "AllCitySql", "AllCityDatesSql" })
            Assert.Contains("(t.\"Kind\" <> 'E' OR @allEvents OR t.\"DistrictId\" = @eventDistrict)", Sql(name));
        foreach (var name in new[] { "AllKeysSql", "AllKeysDatesSql" })
            Assert.Contains("(t.\"Kind\" <> 'E' OR (k.key = ANY(@eventKeys)", Sql(name));
        foreach (var name in new[] { "AllCityDatesSql", "AllKeysDatesSql" })
            Assert.Contains("(t.\"Kind\" = 'R' AND t.\"FeedAt\" >= @fromAt AND t.\"FeedAt\" < @toAt)", Sql(name));
        var q = FeedKit.All(City, from: Today, to: Today.AddDays(2));
        var mine = OutingFeedReader.PersonalSql(FeedPageSpec.Mixed(q, EventScope.None));
        Assert.Contains("(t.\"Kind\" = 'R' AND t.\"FeedAt\" >= @fromAt AND t.\"FeedAt\" < @toAt)", mine);
        var around = OutingFeedReader.PersonalSql(FeedPageSpec.Around(q with { Around = true }, EventScope.None, [City], []));
        Assert.Contains("t.\"CityKey\" = ANY(@keys) AND (t.\"Kind\" <> 'E' OR t.\"CityKey\" = ANY(@eventKeys))", around);
        // The own public event outside the scope stays an event-only rule.
        Assert.Contains("t.\"Kind\" = 'E' AND NOT @allEvents", OutingFeedReader.PersonalSql(FeedPageSpec.Mixed(FeedKit.All(City), EventScope.None)));
    }

    // ------------------------------------------------------------------ card

    private static readonly DateTime Now = new(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);

    private static Row Ride(Action<Row>? change = null)
    {
        var at = new DateTime(2026, 12, 12, 0, 30, 0, DateTimeKind.Utc);
        var r = new Row
        {
            TripId = Guid.NewGuid(), Kind = OutingKinds.Ride, Title = "Sunrise ride", CityKey = City, CityName = "Nainital",
            StateName = "Uttarakhand", StartDate = new DateOnly(2026, 12, 12), EndDate = new DateOnly(2026, 12, 12), EventAt = at,
            MeetName = "Tallital Boat Club", PlaceName = "Naini Lake", PlaceRef = "spot:naini-lake", Seats = 11, MemberCount = 3,
            JoinGender = JoinGenders.Anyone, State = OutingStates.Active, CreatedAt = Now.AddHours(-2), OwnerId = Guid.NewGuid(),
            OwnerName = "Aman Rawat", Visibility = OutingVisibilities.Public,
        };
        change?.Invoke(r);
        return r;
    }

    [Fact]
    public void A_ride_card_has_its_start_instant_meeting_place_and_destination_spot()
    {
        var row = Ride();
        var card = OutingFeedReader.Card(row, new Row(), true, Now, Today);
        Assert.Equal("ride", card.Kind);
        Assert.Equal(OutingDateModes.WireAt, card.When.Mode);
        Assert.Equal(row.EventAt, card.When.EventAt);
        Assert.Null(card.When.StartDate);
        Assert.Equal("Tallital Boat Club", card.MeetName);
        Assert.Null(card.PlaceName);
        Assert.Equal("naini-lake", card.Spot!.SpotId);
        Assert.Equal("Naini Lake", card.Spot.Name);
        Assert.Equal("Nainital", card.City.Name);
        Assert.Equal(OutingWireStatuses.Upcoming, card.Status);
        Assert.Equal(OutingWireStatuses.Live, OutingFeedReader.Card(row, new Row(), true, Now, new DateOnly(2026, 12, 12)).Status);
        Assert.Null(OutingFeedReader.Card(Ride(r => r.PlaceRef = null), new Row(), true, Now, Today).Spot);
    }

    [Fact]
    public void Plan_and_event_cards_never_carry_a_meeting_place()
    {
        var plan = OutingFeedReader.Card(Ride(r => { r.Kind = OutingKinds.Plan; r.DateMode = OutingDateModes.Exact; }), new Row(), true, Now, Today);
        Assert.Null(plan.MeetName);
        Assert.Equal("naini-lake", plan.Spot!.SpotId);
        var ev = OutingFeedReader.Card(Ride(r => r.Kind = OutingKinds.Event), new Row(), true, Now, Today);
        Assert.Null(ev.MeetName);
        Assert.Null(ev.Spot);
        Assert.Equal("Naini Lake", ev.PlaceName);
        Assert.Contains("t.\"MeetName\"", OutingFeedReader.OverlaySql);
        Assert.Null(OutingFeedReader.SpotOf(OutingKinds.Event, "spot:x", "X"));
        Assert.NotNull(OutingFeedReader.SpotOf(OutingKinds.Ride, "spot:x", "X"));
    }

    // ------------------------------------------------------------------ Home: the shared first pages

    private sealed class HeldStore : IFeedPageStore
    {
        public ConcurrentQueue<string> Asked { get; } = new();
        public TaskCompletionSource<string?> Answer { get; } = new();

        public Task<string?> GetAsync(string key)
        {
            Asked.Enqueue(key);
            return Answer.Task;
        }

        public Task SetAsync(string key, string value, TimeSpan ttl, string staleKey, TimeSpan staleTtl) => Task.CompletedTask;

        public Task<bool> TryLockAsync(string lockKey, string token, TimeSpan ttl) => Task.FromResult(true);

        public Task ReleaseAsync(string lockKey, string token) => Task.CompletedTask;
    }

    private static (OutingFeedReader Reader, HeldStore Store) Held()
    {
        var store = new HeldStore();
        var metrics = new OutingMetrics();
        var cache = new OutingFeedCache(store, metrics, NullLogger<OutingFeedCache>.Instance);
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return (new OutingFeedReader(null!, scopes, cache, null!, null!, null!, metrics, TimeProvider.System, null!, null!), store);
    }

    [Fact]
    public void Home_starts_the_ride_district_page_with_the_three_others_and_only_with_an_own_district()
    {
        var (reader, store) = Held();
        reader.StartHomePages(EventScope.InDistrict(District), District);
        FeedPageSpec[] specs =
        [
            FeedPageSpec.Popular(null), FeedPageSpec.ByStart(null, OutingLimits.UpcomingDays),
            FeedPageSpec.LatestEvents(EventScope.InDistrict(District)), FeedPageSpec.RidesDistrict(District),
        ];
        Assert.Equal(specs.Select(s => s.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault)), store.Asked);
        store.Answer.SetResult("|");

        var (none, noneStore) = Held();
        none.StartHomePages(EventScope.All);
        Assert.Equal(3, noneStore.Asked.Count);
        Assert.DoesNotContain(noneStore.Asked, k => k.StartsWith("pf2:r:", StringComparison.Ordinal));
        noneStore.Answer.SetResult("|");
    }

    // ------------------------------------------------------------------ Home: composition (ExploreReader)

    private static ExploreKit Kit(Guid? own = null)
    {
        var kit = new ExploreKit { EventCity = City, OwnDistrict = own };
        kit.Districts.ByCity[City] = ExploreKit.Found(District, "Nainital", City);
        return kit;
    }

    private static List<Guid> Rides(ExploreKit kit, int n)
    {
        var ids = Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids) kit.Feed.Cards[id] = ExploreKit.Card(id, "ride");
        kit.Feed.Rides.AddRange(ids);
        return ids;
    }

    [Fact]
    public async Task Ride_squads_are_the_own_district_rides_in_page_order_capped_at_five()
    {
        var kit = Kit(District);
        var rides = Rides(kit, 8);
        kit.Feed.HiddenForViewer.Add(rides[1]);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal([rides[0], rides[2], rides[3], rides[4], rides[5]], home.RideSquads.Select(c => c.TripId));
        Assert.Equal(OutingLimits.RideSquadsMax, home.RideSquads.Count);
        Assert.Equal([District], kit.Feed.RideDistrictsRead);
        Assert.Equal([(Guid?)District], kit.Feed.RideDistrictsStarted);
        Assert.Single(kit.Feed.OverlayIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_own_district_is_an_empty_rail_with_no_statement_and_travel_mode_never_widens_it(bool travelMode)
    {
        var kit = Kit(null);
        kit.Limits = ExploreKit.LimitsOf(travelMode: travelMode);
        Rides(kit, 3);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Empty(home.RideSquads);
        Assert.NotNull(home.RideSquads);
        Assert.Equal(0, kit.Feed.RideCalls);
        Assert.Equal([(Guid?)null], kit.Feed.RideDistrictsStarted);
    }

    [Fact]
    public async Task Travel_mode_keeps_the_ride_rail_on_the_own_district()
    {
        var kit = Kit(District);
        kit.Limits = ExploreKit.LimitsOf(travelMode: true);
        Rides(kit, 2);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal(2, home.RideSquads.Count);
        Assert.Equal([EventScope.All], kit.Feed.PagesStarted);
        Assert.Equal([District], kit.Feed.RideDistrictsRead);
    }

    [Fact]
    public async Task Rails_latest_events_and_ride_squads_share_one_overlay_call()
    {
        var kit = Kit(District);
        var upcoming = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in upcoming) kit.Feed.Cards[id] = ExploreKit.Card(id, "ride");
        kit.Feed.Rails[FeedSorts.Start].AddRange(upcoming);
        var rides = Rides(kit, 2);
        kit.Feed.Rides.Insert(0, upcoming[0]);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Single(kit.Feed.OverlayIds);
        Assert.Equal(5, kit.Feed.OverlayIds[0].Count);
        Assert.Equal(upcoming, home.Upcoming.Select(c => c.TripId));
        Assert.Equal([upcoming[0], rides[0], rides[1]], home.RideSquads.Select(c => c.TripId));
    }

    [Fact]
    public async Task Blocked_rides_are_topped_up_from_the_rest_of_the_page_in_one_more_call()
    {
        var kit = Kit(District);
        var rides = Rides(kit, OutingLimits.PageDefault);
        foreach (var id in rides.Take(OutingLimits.RideSquadsFirstRead - 2)) kit.Feed.HiddenForViewer.Add(id);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal(rides.Skip(OutingLimits.RideSquadsFirstRead - 2).Take(OutingLimits.RideSquadsMax), home.RideSquads.Select(c => c.TripId));
        Assert.Equal(2, kit.Feed.OverlayIds.Count);
        Assert.Equal(rides.Skip(OutingLimits.RideSquadsFirstRead), kit.Feed.OverlayIds[1]);
    }

    [Fact]
    public async Task Home_statement_budget_grows_by_one_ride_read_only_with_an_own_district()
    {
        var without = Kit(null);
        await without.Reader().HomeAsync(without.Me);
        var with = Kit(District);
        Rides(with, 2);
        await with.Reader().HomeAsync(with.Me);
        Assert.Equal(0, without.Feed.RideCalls);
        Assert.Equal(1, with.Feed.RideCalls);
        Assert.Equal(1, with.Feed.OverlayCalls);
        Assert.Equal(without.Statements + 2, with.Statements);
    }

    [Fact]
    public async Task Happening_is_unchanged_no_ride_read_and_no_ride_member()
    {
        var kit = Kit(District);
        Rides(kit, 3);
        var outcome = await kit.Reader().HappeningAsync(kit.Me, null);
        Assert.True(outcome.Ok);
        Assert.Equal(0, kit.Feed.RideCalls);
        Assert.DoesNotContain(typeof(HappeningDto).GetProperties(), p => p.Name.Contains("Ride", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ next up (Home card)

    [Fact]
    public void Next_up_ride_has_a_stay_part_and_never_a_taxi()
    {
        var ride = new NextUpItemDto { GoingCount = 2 };
        NextUpReader.Arrange(ride, OutingKinds.Ride, [], null);
        Assert.NotNull(ride.Stay);
        Assert.Null(ride.Taxi);
        Assert.False(ride.CanRequestTaxi);

        var plan = new NextUpItemDto { GoingCount = 2 };
        NextUpReader.Arrange(plan, OutingKinds.Plan, [], null);
        Assert.NotNull(plan.Stay);
        Assert.NotNull(plan.Taxi);
        Assert.True(plan.CanRequestTaxi);

        var ev = new NextUpItemDto { GoingCount = 2 };
        NextUpReader.Arrange(ev, OutingKinds.Event, [], null);
        Assert.Null(ev.Stay);
        Assert.NotNull(ev.Taxi);
    }

    [Fact]
    public void Next_up_lists_a_ride_from_today_and_its_open_money_after_it_ended()
    {
        Assert.Contains("(b.\"Kind\" = 'R' AND b.\"StartDate\" >= @today)", NextUpReader.TripsSql);
        Assert.Contains("WHERE b.\"Kind\" <> 'E' AND (b.\"State\"", NextUpReader.TripsSql);
    }

    [Fact]
    public void Seeker_feed_card_of_a_ride_has_one_stay_part()
    {
        var trip = new Trip { Id = Guid.NewGuid(), Kind = OutingKinds.Ride, Title = "Ride", CityName = "Nainital", StartDate = Today.AddDays(5), EndDate = Today.AddDays(5) };
        var card = SeekerFeedReader.TripCard(trip, [], null, Today);
        Assert.Equal(1, card.Total);
        Assert.Equal(0, card.Done);
        Assert.Equal(SeekerNextStepKinds.Stay, card.NextStep!.Kind);
        var ev = SeekerFeedReader.TripCard(new Trip { Kind = OutingKinds.Event, CityName = "N", StartDate = Today }, [], null, Today);
        Assert.Equal(1, ev.Total);
        Assert.Equal(SeekerNextStepKinds.Taxi, ev.NextStep!.Kind);
        Assert.Equal(2, SeekerFeedReader.TripCard(new Trip { Kind = OutingKinds.Plan, CityName = "N", StartDate = Today }, [], null, Today).Total);
    }

    // ------------------------------------------------------------------ pushes and reminders

    [Fact]
    public void Push_copy_calls_it_a_ride()
    {
        var trip = Guid.NewGuid();
        Assert.Equal("ride", OutingPushCopy.KindWord(OutingKinds.Ride));
        Assert.Equal("event", OutingPushCopy.KindWord(OutingKinds.Event));
        Assert.Equal("plan", OutingPushCopy.KindWord(OutingKinds.Plan));
        Assert.Equal("Aman asked to join your ride.", OutingPushCopy.JoinRequest(Guid.NewGuid(), trip, OutingKinds.Ride, "Aman Rawat", Now).Body);
        var invite = OutingPushCopy.Invite(Guid.NewGuid(), Guid.NewGuid(), 1, trip, OutingKinds.Ride, "Aman");
        Assert.Equal("Ride invite", invite.Title);
        Assert.Equal("Aman invited you to a ride.", invite.Body);
        Assert.Equal("Ride cancelled", OutingPushCopy.Deleted(Guid.NewGuid(), trip, OutingKinds.Ride, "Aman").Title);
        Assert.Equal("Removed from a ride", OutingPushCopy.Removed(Guid.NewGuid(), trip, OutingKinds.Ride, Now).Title);
        Assert.Contains("\"kind\":\"ride\"", OutingPushCopy.Removed(Guid.NewGuid(), trip, OutingKinds.Ride, Now).ArgsJson);
    }

    [Fact]
    public void Friend_post_of_a_ride_names_the_destination()
    {
        var to = FriendPostPushCopy.Posted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OutingKinds.Ride, "Aman Rawat", Today, "Naini Lake", "Sunrise ride");
        Assert.Equal("New ride from Aman", to.Title);
        Assert.Equal("Aman is planning a bike ride to Naini Lake.", to.Body);
        var bare = FriendPostPushCopy.Posted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OutingKinds.Ride, "Aman", Today, null, "Sunrise ride");
        Assert.Equal("Aman is planning a new bike ride.", bare.Body);
        Assert.Equal("New trip from Aman",
            FriendPostPushCopy.Posted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OutingKinds.Plan, "Aman", Today, "Nainital", null).Title);
        Assert.Equal("Aman created an event: Boat race.",
            FriendPostPushCopy.Posted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OutingKinds.Event, "Aman", Today, null, "Boat race").Body);
    }

    private static readonly ArrangePart NoneYet = ArrangePart.Nothing;

    [Fact]
    public void Ride_reminders_name_the_ride_and_only_the_stay()
    {
        Assert.Equal("Your ride is in 9 days", TripReminderNotifications.FirstTitle(OutingKinds.Ride, 9));
        Assert.Equal("Your trip is in 15 days", TripReminderNotifications.FirstTitle(OutingKinds.Plan, 15));
        Assert.Equal("Find your stay.", TripReminderNotifications.MemberFirstBody(OutingKinds.Ride));
        Assert.Equal("Your ride is today", TripReminderNotifications.TodayTitleOf(OutingKinds.Ride));
        Assert.Equal("Your event is today", TripReminderNotifications.TodayTitleOf(OutingKinds.Event));
        Assert.Equal("Your trip starts today", TripReminderNotifications.TodayTitleOf(OutingKinds.Plan));
        Assert.Equal("A ride you joined starts soon.", TripReminderNotifications.MemberStartsInBody(OutingKinds.Ride));
        Assert.Equal("A ride you joined starts today.", TripReminderNotifications.MemberTodayBody(OutingKinds.Ride));
        Assert.Equal("Find your stay.", TripReminderNotifications.FirstOwnerBody(NoneYet, null));
        Assert.Equal("Stay not picked yet.", TripReminderNotifications.StillMissingBody(NoneYet, null));
        Assert.Null(TripReminderNotifications.StillMissingBody(new ArrangePart(ArrangeStates.Booked), null));
        Assert.Equal("Your ride", TripTimerService.ReminderTitleOf(OutingKinds.Ride));
        Assert.Equal("Your plan", TripTimerService.ReminderTitleOf(OutingKinds.Plan));
        Assert.Equal("Stay not picked yet.", TripTimerService.OwnerStartsInBody(OutingKinds.Ride, Guid.NewGuid(), [], null));
        Assert.Contains("t.\"Kind\" = 'R'", TripHeadsUpRunner.CandidatesSql);
    }

    [Fact]
    public void Nearby_digest_uses_the_meeting_point_of_a_ride()
        => Assert.Contains("ST_MakePoint(COALESCE(t.\"MeetLongitude\", t.\"CityLongitude\"), COALESCE(t.\"MeetLatitude\", t.\"CityLatitude\"))",
            NearbyDigestJob.ChunkSql);

    [Fact]
    public void Locked_notice_of_only_rides_says_ride()
        => Assert.Contains("WHEN bool_and(l.\"Kind\" = 'R') THEN 'R'", NoticeReader.TabFirstPageSql);

    // ------------------------------------------------------------------ counts, health, reports

    [Fact]
    public void Social_me_has_the_ride_limit_and_the_joined_ride_count()
    {
        var limits = ExploreKit.LimitsOf() with { Rides = 1, FreeRides = 1, PaidRides = 6 };
        var counts = OwnerCounts.Zero with { OpenRides = 1, LockedRides = 2 };
        var dto = SocialProfileService.LimitsOf(limits, counts);
        Assert.Equal(1, dto.Rides.Limit);
        Assert.Equal(1, dto.Rides.Used);
        Assert.Equal(2, dto.Rides.Locked);
        Assert.Equal(1, dto.Rides.FreeLimit);
        Assert.Equal(6, dto.Rides.PaidLimit);
        Assert.Contains("count(*) FILTER (WHERE x.\"Kind\" = 'R')::int AS \"JoinedRides\"", SocialProfileService.MeCountsSql);
        Assert.Contains("t.\"Kind\" = 'R'", OutingHealthHandler.CountsSql);
        Assert.Contains("AS \"PublicRides\"", OutingHealthHandler.CountsSql);
    }

    [Fact]
    public void A_ride_report_is_an_outing_report_with_a_trip_id()
    {
        Assert.True(SocialReportService.IsOuting(SocialReportTypes.Ride));
        Assert.False(SocialReportService.IsOuting(SocialReportTypes.Message));
        var validator = new SocialReportRequestValidator();
        Assert.True(validator.Validate(new SocialReportRequest { Scope = "Ride", TripId = Guid.NewGuid(), ReasonId = Guid.NewGuid() }).IsValid);
        Assert.False(validator.Validate(new SocialReportRequest { Scope = "Ride", ReasonId = Guid.NewGuid() }).IsValid);
        Assert.Contains("'Ride'", TripCompactionStore.EligibleSql);
    }
}
