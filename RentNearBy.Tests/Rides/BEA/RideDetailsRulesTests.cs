using System.Text.Json;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Explore;
using RentNearBy.Tests.TaxiRequests;

namespace RentNearBy.Tests.Rides.BEA;

// Lane BE-A: what hangs off a ride after create: stay (one night, 15 day window), no taxi on any path, complete after the
// start time, travel = party only, places without day labels, the page and card shape (meeting point, destination spot).
public class RideDetailsRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = IstTime.TodayIst(Now);
    private static readonly DateOnly Day = Today.AddDays(5);

    private static string Read(params string[] p) => File.ReadAllText(Path.Combine([ExploreRouteTests.Root(), .. p])).Replace("\r", "");

    // ---------------------------------------------------------------- stay: one night from the ride day (D11)

    [Fact]
    public void A_ride_reads_as_an_exact_one_night_stay()
    {
        var f = TripStayFacts.Of(OutingKinds.Ride, null, Day, Day, null);
        Assert.Equal(OutingDateModes.Exact, f.DateMode);
        Assert.Equal((Day, Day.AddDays(OutingLimits.RideStayNights)), (f.Start!.Value, f.End!.Value));
        Assert.Equal(1, OutingLimits.RideStayNights);
        Assert.Equal(Day.AddDays(1), TripStayDates.StayEnd(OutingKinds.Ride, Day, Day));
        Assert.Equal(Day, TripStayDates.StayEnd(OutingKinds.Plan, Day.AddDays(-2), Day));
        Assert.Null(TripStayDates.StayEnd(OutingKinds.Ride, null, null));
    }

    [Fact]
    public void Plan_and_event_stay_facts_are_unchanged()
    {
        var plan = TripStayFacts.Of(OutingKinds.Plan, OutingDateModes.Rough, null, null, 3);
        Assert.Equal(new TripStayFacts(OutingKinds.Plan, OutingDateModes.Rough, null, null, 3), plan);
        var ev = TripStayFacts.Of(OutingKinds.Event, null, Day, Day, null);
        Assert.Equal(SocialErrorTypes.StayNotForEvents, TripStayDates.Check(ev, Day, Day.AddDays(1), Today)!.Type);
    }

    [Fact]
    public void The_ride_night_is_accepted_and_nothing_else()
    {
        var f = TripStayFacts.Of(OutingKinds.Ride, null, Day, Day, null);
        Assert.Null(TripStayDates.Check(f, Day, Day.AddDays(1), Today));
        Assert.Equal(SocialErrorTypes.StayDatesOutsideTrip, TripStayDates.Check(f, Day, Day.AddDays(2), Today)!.Type);
        Assert.Equal(SocialErrorTypes.StayDatesOutsideTrip, TripStayDates.Check(f, Day.AddDays(-1), Day, Today)!.Type);
        Assert.Equal(SocialErrorTypes.StayDatesOutsideTrip, TripStayDates.Check(f, Day.AddDays(1), Day.AddDays(2), Today)!.Type);
        // The ride day passed.
        Assert.Equal(SocialErrorTypes.DayInPast, TripStayDates.Check(f, Day, Day.AddDays(1), Day.AddDays(1))!.Type);
        Assert.Equal((Day, Day.AddDays(1)), TripStayDates.Window(f.Start!.Value, f.End!.Value, Today));
    }

    [Fact]
    public void Every_stay_path_builds_the_ride_window()
    {
        Assert.Contains("TripStayFacts.Of(trip.Kind, trip.DateMode, trip.StartDate, trip.EndDate, trip.WindowMonths)",
            Read("RentNearBy.Api", "Handlers", "TripEnquiryHandlers.cs"));
        Assert.Contains("var facts = TripEnquiryHandlers.StayFacts(trip);", Read("RentNearBy.Api", "Handlers", "TripMyEnquiryHandlers.cs"));
        // Host offer, revised offer, change request and the traveller change read the same stay end.
        const string select = "EndDate = TripStayDates.StayEnd(t.Kind, t.StartDate, t.EndDate)";
        Assert.Equal(3, Count(Read("RentNearBy.Api", "Handlers", "TripOwnerHandlers.cs"), select));
        Assert.Equal(2, Count(Read("RentNearBy.Api", "Handlers", "TripEnquiryHandlers.cs"), select));
        Assert.DoesNotContain("new { t.StartDate, t.EndDate }", Read("RentNearBy.Api", "Handlers", "TripOwnerHandlers.cs"));
        // The shortlist refuses only an event.
        Assert.Contains("trip.Kind == RentNearBy.Core.Models.Outings.OutingKinds.Event", Read("RentNearBy.Api", "Handlers", "TripShortlistHandlers.cs"));
    }

    private static int Count(string text, string part)
    {
        var n = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    // The stay card: from 15 days before the ride day, until the ride day ends (TripArrangeRules, no edit).
    [Fact]
    public void The_stay_card_shows_inside_the_15_day_window_only()
    {
        bool Shown(DateOnly today, bool owner = false, bool hasAny = false)
            => TripArrangeRules.Shown(OutingKinds.Ride, null, Day, Day, completed: false, today, owner, hasAny);
        Assert.False(Shown(Day.AddDays(-TripArrangeRules.ShowDays - 1)));
        Assert.True(Shown(Day.AddDays(-TripArrangeRules.ShowDays - 1), owner: true, hasAny: true));
        Assert.True(Shown(Day.AddDays(-TripArrangeRules.ShowDays)));
        Assert.True(Shown(Day));
        Assert.False(Shown(Day.AddDays(1), owner: true, hasAny: true));
        Assert.False(TripArrangeRules.Shown(OutingKinds.Ride, null, Day, Day, completed: true, Day, true, true));
    }

    // ---------------------------------------------------------------- taxi: never (D10, point 30)

    [Fact]
    public void Taxi_rule_refuses_a_ride_first()
    {
        var e = TaxiRequestCreateRules.RideRefusal(OutingKinds.Ride)!;
        Assert.Equal((409, SocialErrorTypes.TaxiNotForRides), (e.Status, e.Type));
        Assert.Equal("Taxi is not available for a bike ride.", e.Message);
        Assert.Null(TaxiRequestCreateRules.RideRefusal(OutingKinds.Plan));
        Assert.Null(TaxiRequestCreateRules.RideRefusal(OutingKinds.Event));

        // Even a body that breaks every other rule is told only that a ride has no taxi.
        var facts = TaxiRequestCreateRulesTests.Facts() with { Kind = OutingKinds.Ride };
        var body = TaxiRequestCreateRulesTests.Body(pickup: false, sightseeing: false, drop: false, seats: 3);
        TaxiRequestCreateRulesTests.Refused(TaxiRequestCreateRules.Check(body, facts), 409, SocialErrorTypes.TaxiNotForRides);
        Assert.Null(TaxiRequestCreateRules.Check(TaxiRequestCreateRulesTests.Body(), TaxiRequestCreateRulesTests.Facts()).Error);
    }

    [Fact]
    public void Every_taxi_path_refuses_a_ride_before_anything_else()
    {
        var handlers = Read("RentNearBy.Api", "Handlers", "TaxiRequests", "TaxiRequestHandlers.cs");
        var pickup = handlers[handlers.IndexOf("public static async Task<IResult> PickupPlaces", StringComparison.Ordinal)..];
        pickup = pickup[..pickup.IndexOf("// T2", StringComparison.Ordinal)];
        Assert.True(pickup.IndexOf("RideRefusal(trip.Kind)", StringComparison.Ordinal) is > 0 and var at
                    && at < pickup.IndexOf("DatesRequired", StringComparison.Ordinal)
                    && at < pickup.IndexOf("places.GetAsync", StringComparison.Ordinal));

        var create = handlers[handlers.IndexOf("public static async Task<IResult> Create(", StringComparison.Ordinal)..];
        create = create[..create.IndexOf("// T3", StringComparison.Ordinal)];
        Assert.True(create.IndexOf("CheckTaxiTripAsync", StringComparison.Ordinal) < create.IndexOf("ValidateAsync", StringComparison.Ordinal));
        Assert.Contains("TaxiRequestCreateRules.RideRefusal(rows[0].Kind)", handlers);

        var service = Read("RentNearBy.Infrastructure", "Services", "TaxiRequests", "TaxiRequestService.cs");
        var head = service[..service.IndexOf("private async Task<TaxiRequestResult> CreateCoreAsync", StringComparison.Ordinal)];
        Assert.True(head.IndexOf("RideRefusal(trip.Kind)", StringComparison.Ordinal) < head.IndexOf("rateLimiter.CheckAsync", StringComparison.Ordinal));
        Assert.True(head.IndexOf("RideRefusal(trip.Kind)", StringComparison.Ordinal) < head.IndexOf("FindByClientIdAsync", StringComparison.Ordinal));
        // The legacy taxi enquiry stays closed for every kind.
        Assert.Contains("if (request.Kind != TripEnquiryKinds.Stay)", Read("RentNearBy.Api", "Handlers", "TripEnquiryHandlers.cs"));
    }

    // ---------------------------------------------------------------- complete, travel, places

    [Fact]
    public void A_ride_completes_after_its_start_time()
    {
        var at = Now.AddHours(3);
        Assert.False(OutingClock.CanComplete(OutingKinds.Ride, null, Day, at, Now));
        Assert.True(OutingClock.CanComplete(OutingKinds.Ride, null, Day, at, at));
        Assert.False(OutingClock.CanComplete(OutingKinds.Ride, null, Day, null, Now));
    }

    [Fact]
    public void Travel_of_a_ride_is_party_only()
    {
        var f = new TripTravelFacts(OutingKinds.Ride, null, Day, Day, null, null, Now.AddDays(5), OutingClock.EndsAtEvent(Now.AddDays(5)), null, null);
        var refused = TripTravelRules.Check(new TravelRequest { Adults = 2, When = new WhenRequest { Mode = OutingDateModes.WireExact } }, f, Today, Now);
        Assert.Equal(SocialErrorTypes.InvalidPlan, refused.ErrorType);
        var ok = TripTravelRules.Check(new TravelRequest { Adults = 3, Children = 1 }, f, Today, Now);
        Assert.Null(ok.ErrorType);
        Assert.Equal((null, Day, Day, (short)3, (short)1), (ok.Write!.DateMode, ok.Write.Start, ok.Write.End, ok.Write.Adults, ok.Write.Children));
    }

    [Fact]
    public void Places_of_a_ride_are_allowed_without_day_labels()
    {
        Assert.False(OutingClock.IsValidDay(1, null, Day, Day));
        Assert.Contains("if (!OutingKinds.HasDestination(row.Kind)) return Invalid(OutingFields.FieldPlaces);",
            Read("RentNearBy.Infrastructure", "Services", "Outings", "OutingPlacesService.cs"));
    }

    [Fact]
    public void Only_a_timed_outing_moves_its_start_time_on_edit()
        => Assert.Contains("if (!OutingKinds.IsTimed(own.Kind) || !OutingClock.IsValidEventTime",
            Read("RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"));

    // ---------------------------------------------------------------- card and page (2.2)

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static OutingPageRow RideRow(bool spot = true)
    {
        var at = IstTime.IstMidnightUtc(Day).AddHours(6);
        return new OutingPageRow
        {
            OwnerUserId = Guid.NewGuid(), Visibility = OutingVisibilities.Public, State = OutingStates.Active, TripId = Guid.NewGuid(),
            Kind = OutingKinds.Ride, JoinGender = JoinGenders.Anyone, Title = "Sunday lake ride", About = "Easy pace.", CityKey = 210000001,
            CityName = "Nainital", StateName = "Uttarakhand", CityLatitude = 29.38, CityLongitude = 79.45, StartDate = Day, EndDate = Day,
            EventAt = at, PlaceName = spot ? "Naini Lake" : null, PlaceRef = spot ? "spot:Q123" : null,
            PlaceLatitude = spot ? 29.39 : null, PlaceLongitude = spot ? 79.46 : null, SpotImage = null,
            MeetName = "Kathgodam Station", MeetDetail = "Nainital district", MeetLandmark = "Gate 2, near the tea stall",
            MeetLatitude = 29.27, MeetLongitude = 79.54, Seats = 11, MemberCount = 2, EditVersion = 1, PlacesVersion = 1, CreatedAt = Now,
            OwnerName = "Aman Rawat", LivePublic = true, NotBlocked = true, NoBlockWithMembers = true, OwnerActive = true,
            ViewerGender = SocialGenders.Male, ChatRoomId = Guid.NewGuid(),
        };
    }

    [Fact]
    public void The_ride_page_points_at_the_meeting_point_and_carries_the_meet_block()
    {
        var r = RideRow();
        var page = OutingReader.ToPage(r, OutingAccessGate.Decide(r.Facts()), Now, "https://x.test", null);
        Assert.Equal(OutingKinds.WireRide, page.Kind);
        Assert.Equal((29.27, 79.54), (page.Point.Latitude, page.Point.Longitude));
        Assert.Equal("Kathgodam Station", page.Meet!.Name);
        Assert.Equal("Nainital district", page.Meet.Detail);
        Assert.Equal("Gate 2, near the tea stall", page.Meet.Landmark);
        Assert.Equal((29.27, 79.54), (page.Meet.Latitude, page.Meet.Longitude));
        Assert.Null(page.Place);
        Assert.Null(page.PlaceName);
        Assert.Equal("Kathgodam Station", page.MeetName);
        Assert.Equal(OutingDateModes.WireAt, page.When.Mode);
        Assert.Equal(r.EventAt, page.When.EventAt);
        Assert.Equal("Q123", page.Spot!.SpotId);
        Assert.Equal("Naini Lake", page.Spot.Name);
        Assert.Equal("Nainital", page.City.Name);
        var json = JsonSerializer.Serialize(page, Web);
        Assert.Contains("\"meet\":{", json);
        Assert.Contains("\"meetName\":\"Kathgodam Station\"", json);
    }

    [Fact]
    public void A_ride_owner_is_never_offered_a_taxi()
    {
        var r = RideRow();
        r.IsOwner = true;
        var arrange = OutingReader.ToPage(r, OutingAccessGate.Decide(r.Facts()), Now, "https://x.test", null).Member!.Arrange!;
        Assert.True(arrange.Show);
        Assert.False(arrange.CanRequestTaxi);
        r.TaxiRequestActive = true;
        Assert.False(OutingReader.ToPage(r, OutingAccessGate.Decide(r.Facts()), Now, "https://x.test", null).Member!.Arrange!.CanRequestTaxi);
    }

    [Fact]
    public void The_ride_card_is_live_on_its_day_and_a_ride_without_a_spot_has_none()
    {
        var r = RideRow(spot: false);
        var card = OutingReader.ToCard(r, OutingMyStates.None, IstTime.IstMidnightUtc(Day).AddHours(2), null);
        Assert.Equal(OutingWireStatuses.Live, card.Status);
        Assert.Null(card.Spot);
        Assert.Null(card.CoverUrl);
        Assert.Equal("Kathgodam Station", card.MeetName);
        Assert.Equal(OutingWireStatuses.Upcoming, OutingReader.ToCard(r, OutingMyStates.None, Now, null).Status);
    }

    [Fact]
    public void Plan_and_event_carry_no_meeting_point()
    {
        foreach (var kind in new[] { OutingKinds.Plan, OutingKinds.Event })
        {
            var r = RideRow();
            r.Kind = kind;
            r.DateMode = kind == OutingKinds.Plan ? OutingDateModes.Exact : null;
            var page = OutingReader.ToPage(r, OutingAccessGate.Decide(r.Facts()), Now, "https://x.test", null);
            Assert.Null(page.Meet);
            Assert.Null(page.MeetName);
            var json = JsonSerializer.Serialize(page, Web);
            Assert.DoesNotContain("\"meet\"", json);
            Assert.DoesNotContain("meetName", json);
            Assert.NotEqual((29.27, 79.54), (page.Point.Latitude, page.Point.Longitude));
        }
    }

    [Fact]
    public void Every_card_statement_reads_the_meeting_point()
    {
        var reader = Read("RentNearBy.Infrastructure", "Services", "Outings", "OutingReader.cs");
        Assert.Contains("t.\"MeetName\", t.\"MeetDetail\", t.\"MeetLandmark\", t.\"MeetLatitude\", t.\"MeetLongitude\"", reader);
        Assert.Contains("if (!OutingKinds.HasDestination(row.Kind)) return null;", reader);
    }
}
