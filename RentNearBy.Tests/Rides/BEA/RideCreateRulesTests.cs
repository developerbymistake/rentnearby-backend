using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Explore;

namespace RentNearBy.Tests.Rides.BEA;

// Lane BE-A: the create contract of a bike ride (SPEC 2.1): validator shape, the service field rules in order, the district
// of the meeting point and the new-account public brake per kind.
public class RideCreateRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);
    private const long City = 210000001;

    private static MeetPointRequest Meet(string? name = "Tallital Boat Club, Nainital", string? landmark = "In front of the boat club gate",
        double? lat = 29.38, double? lng = 79.46, string? detail = "Nainital district")
        => new() { Name = name, Detail = detail, Landmark = landmark, Latitude = lat, Longitude = lng };

    internal static CreateTripRequest Ride(Action<CreateTripRequest>? change = null)
    {
        var r = new CreateTripRequest
        {
            ClientTripId = Guid.NewGuid(), Kind = OutingKinds.WireRide, Title = "Sunday lake ride", About = "Easy pace.", Seats = 11,
            JoinGender = JoinGenders.Anyone, Visibility = OutingVisibilities.WirePublic, CityKey = City,
            EventAt = new DateTimeOffset(Now.AddDays(5)), Meet = Meet(),
        };
        change?.Invoke(r);
        return r;
    }

    private static IReadOnlyList<string> Codes(CreateTripRequest r)
        => new CreateTripRequestValidator().Validate(r).Errors.Select(e => e.ErrorCode).ToList();

    // ---------------------------------------------------------------- validator (shape)

    [Fact]
    public void A_full_ride_body_passes_the_validator()
        => Assert.Empty(Codes(Ride()));

    [Theory]
    [InlineData("when", OutingFields.FieldWhen)]
    [InlineData("devicePoint", OutingFields.FieldDevicePoint)]
    [InlineData("eventAt", OutingFields.FieldEventAt)]
    [InlineData("cityKey", OutingFields.FieldCityKey)]
    [InlineData("cityKeyZero", OutingFields.FieldCityKey)]
    [InlineData("meet", OutingFields.FieldMeet)]
    [InlineData("meetOutsideIndia", OutingFields.FieldMeet)]
    [InlineData("meetNoPoint", OutingFields.FieldMeet)]
    [InlineData("meetNoName", OutingFields.FieldMeet)]
    [InlineData("meetNoLandmark", OutingFields.FieldMeetLandmark)]
    public void Validator_matrix_of_a_ride(string broken, string field)
    {
        var r = Ride(b =>
        {
            switch (broken)
            {
                case "when": b.When = new WhenRequest { Mode = OutingDateModes.WireExact }; break;
                case "devicePoint": b.DevicePoint = new DevicePointRequest { Latitude = 29.38, Longitude = 79.46 }; break;
                case "eventAt": b.EventAt = null; break;
                case "cityKey": b.CityKey = null; break;
                case "cityKeyZero": b.CityKey = 0; break;
                case "meet": b.Meet = null; break;
                case "meetOutsideIndia": b.Meet = Meet(lat: 51.5, lng: -0.12); break;
                case "meetNoPoint": b.Meet = Meet(lat: null); break;
                case "meetNoName": b.Meet = Meet(name: " "); break;
                case "meetNoLandmark": b.Meet = Meet(landmark: null); break;
            }
        });
        Assert.Contains(field, Codes(r));
    }

    [Theory]
    [InlineData(OutingKinds.WirePlan)]
    public void A_plan_body_with_a_meeting_point_is_refused(string kind)
    {
        var r = Ride(b =>
        {
            b.Kind = kind;
            b.Meet = Meet();
        });
        Assert.Contains(OutingFields.FieldMeet, Codes(r));
    }

    [Fact]
    public void An_event_body_needs_a_meeting_point_as_a_ride_does()
    {
        var without = Ride(b =>
        {
            b.Kind = OutingKinds.WireEvent;
            b.Meet = null;
        });
        Assert.Contains(OutingFields.FieldMeet, Codes(without));
        var noLandmark = Ride(b =>
        {
            b.Kind = OutingKinds.WireEvent;
            b.Meet = Meet(landmark: null);
        });
        Assert.Contains(OutingFields.FieldMeetLandmark, Codes(noLandmark));
        var given = Ride(b =>
        {
            b.Kind = OutingKinds.WireEvent;
            b.Meet = Meet();
        });
        Assert.DoesNotContain(OutingFields.FieldMeet, Codes(given));
    }

    [Fact]
    public void A_plan_body_without_meet_has_no_meet_error()
    {
        var plan = Ride(b =>
        {
            b.Kind = OutingKinds.WirePlan;
            b.Meet = null;
            b.EventAt = null;
            b.When = new WhenRequest { Mode = OutingDateModes.WireRough, Months = 2 };
        });
        Assert.DoesNotContain(OutingFields.FieldMeet, Codes(plan));
    }

    // ---------------------------------------------------------------- service field rules (first failure wins)

    [Fact]
    public void Service_rules_pass_a_full_ride()
        => Assert.Null(OutingService.RideFieldError(Ride(), Now));

    public static TheoryData<string, string, string> ServiceCases => new()
    {
        { "when", SocialErrorTypes.InvalidPlan, OutingFields.FieldWhen },
        { "devicePoint", SocialErrorTypes.InvalidPlan, OutingFields.FieldDevicePoint },
        { "noEventAt", SocialErrorTypes.InvalidPlan, OutingFields.FieldEventAt },
        { "tooSoon", SocialErrorTypes.InvalidPlan, OutingFields.FieldEventAt },
        { "tooFar", SocialErrorTypes.InvalidPlan, OutingFields.FieldEventAt },
        { "noCity", SocialErrorTypes.InvalidPlan, OutingFields.FieldCityKey },
        { "noMeet", SocialErrorTypes.InvalidPlan, OutingFields.FieldMeet },
        { "outsideIndia", SocialErrorTypes.InvalidPlan, OutingFields.FieldMeet },
        { "shortName", SocialErrorTypes.InvalidPlan, OutingFields.FieldMeet },
        { "phoneInName", SocialErrorTypes.TextNotAllowed, OutingFields.FieldMeet },
        { "longName", SocialErrorTypes.TextTooLong, OutingFields.FieldMeet },
        { "shortLandmark", SocialErrorTypes.InvalidPlan, OutingFields.FieldMeetLandmark },
        { "phoneLandmark", SocialErrorTypes.TextNotAllowed, OutingFields.FieldMeetLandmark },
        { "longLandmark", SocialErrorTypes.TextTooLong, OutingFields.FieldMeetLandmark },
    };

    [Theory]
    [MemberData(nameof(ServiceCases))]
    public void Service_rule_matrix(string broken, string type, string field)
    {
        var r = Ride(b =>
        {
            switch (broken)
            {
                case "when": b.When = new WhenRequest { Mode = OutingDateModes.WireExact }; break;
                case "devicePoint": b.DevicePoint = new DevicePointRequest { Latitude = 29.38, Longitude = 79.46 }; break;
                case "noEventAt": b.EventAt = null; break;
                case "tooSoon": b.EventAt = new DateTimeOffset(Now.AddMinutes(OutingLimits.EventMinLeadMinutes - 1)); break;
                case "tooFar": b.EventAt = new DateTimeOffset(Now.AddDays(OutingLimits.EventAheadDays).AddMinutes(1)); break;
                case "noCity": b.CityKey = null; break;
                case "noMeet": b.Meet = null; break;
                case "outsideIndia": b.Meet = Meet(lat: 5.9); break;
                case "shortName": b.Meet = Meet(name: "A"); break;
                case "phoneInName": b.Meet = Meet(name: "Call 9876543210"); break;
                case "longName": b.Meet = Meet(name: new string('a', OutingLimits.MeetNameMax + 1)); break;
                case "shortLandmark": b.Meet = Meet(landmark: "ab"); break;
                case "phoneLandmark": b.Meet = Meet(landmark: "9876543210"); break;
                case "longLandmark": b.Meet = Meet(landmark: new string('a', OutingLimits.MeetLandmarkMax + 1)); break;
            }
        });
        var error = OutingService.RideFieldError(r, Now);
        Assert.NotNull(error);
        Assert.Equal(type, error!.Value.Type);
        Assert.Contains($"field = {field}", error.Value.Data!.ToString());
    }

    [Fact]
    public void First_failure_wins_when_comes_before_meet()
    {
        var r = Ride(b =>
        {
            b.When = new WhenRequest { Mode = OutingDateModes.WireExact };
            b.Meet = null;
        });
        Assert.Contains($"field = {OutingFields.FieldWhen}", OutingService.RideFieldError(r, Now)!.Value.Data!.ToString());
    }

    [Fact]
    public void The_start_time_rule_is_the_event_rule()
    {
        Assert.Null(OutingService.RideFieldError(Ride(b => b.EventAt = new DateTimeOffset(Now.AddMinutes(OutingLimits.EventMinLeadMinutes))), Now));
        Assert.Null(OutingService.RideFieldError(Ride(b => b.EventAt = new DateTimeOffset(Now.AddDays(OutingLimits.EventAheadDays))), Now));
    }

    [Fact]
    public void An_unusable_meet_detail_is_dropped_never_refused()
    {
        Assert.Null(OutingService.RideFieldError(Ride(b => b.Meet = Meet(detail: new string('a', 200))), Now));
        Assert.Null(OutingFields.MeetDetail(new string('a', 200)));
    }

    [Fact]
    public void A_ride_gets_one_date_from_its_start_time()
    {
        var at = new DateTime(2026, 12, 12, 0, 30, 0, DateTimeKind.Utc); // 06:00 IST
        Assert.Equal(new DateOnly(2026, 12, 12), OutingClock.EventDate(at));
        Assert.Equal(IstTime.IstMidnightUtc(new DateOnly(2026, 12, 13)), OutingClock.EndsAtEvent(at));
    }

    // ---------------------------------------------------------------- district of the meeting point (D5)

    private const double MeetLat = 29.60, MeetLng = 79.80, CityLat = 29.38, CityLng = 79.45;
    private static readonly Guid MeetDistrict = Guid.NewGuid();
    private static readonly Guid CityDistrict = Guid.NewGuid();

    private static Func<double, double, Task<Guid?>> Map(List<(double, double)> asked) => (lat, lng) =>
    {
        asked.Add((lat, lng));
        Guid? found = (lat, lng) switch
        {
            (MeetLat, MeetLng) => MeetDistrict,
            (CityLat, CityLng) => CityDistrict,
            _ => null,
        };
        return Task.FromResult(found);
    };

    [Fact]
    public async Task A_ride_lies_in_the_district_of_its_meeting_point_never_the_destination()
    {
        var asked = new List<(double, double)>();
        Assert.Equal(MeetDistrict, await OutingService.ResolveDistrictAsync(Map(asked), OutingKinds.Ride, MeetLat, MeetLng, CityLat, CityLng));
        Assert.Equal([(MeetLat, MeetLng)], asked);
    }

    [Fact]
    public async Task A_meeting_point_outside_every_active_district_gives_null_not_the_city()
    {
        var asked = new List<(double, double)>();
        Assert.Null(await OutingService.ResolveDistrictAsync(Map(asked), OutingKinds.Ride, 10, 77, CityLat, CityLng));
        Assert.Equal([(10d, 77d)], asked);
        Assert.Null(await OutingService.ResolveDistrictAsync(Map([]), OutingKinds.Ride, null, null, CityLat, CityLng));
    }

    [Fact]
    public void The_create_path_resolves_the_ride_district_from_the_meeting_point()
    {
        var src = File.ReadAllText(Path.Combine(ExploreRouteTests.Root(), "RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"));
        Assert.Contains("DistrictOfAsync(trip.Kind, trip.MeetLatitude, trip.MeetLongitude, trip.CityLatitude, trip.CityLongitude)", src);
        // A ride never gets the event venue (the destination city is no venue).
        var fill = src[src.IndexOf("private async Task<(string Type, object? Data)?> FillRideAsync", StringComparison.Ordinal)..];
        fill = fill[..fill.IndexOf("public static (string Type, object? Data)? RideFieldError", StringComparison.Ordinal)];
        Assert.DoesNotContain("SetVenue", fill);
        Assert.DoesNotContain("eventCity", fill);
        Assert.Contains("OutingKinds.Ride => await FillRideAsync", src);
        Assert.Contains("!OutingKinds.HasDestination(kind) || string.IsNullOrWhiteSpace(spotId)", src);
    }

    // ---------------------------------------------------------------- new-account public brake per kind

    private static OutingCreatorHead Head(TimeSpan age, int plans = 0, int events = 0, int rides = 0, bool returning = false, DateTime? held = null) => new()
    {
        AccountCreatedAt = Now - age, HasProfile = true, Gender = SocialGenders.Male, PublicPlans = plans, PublicEvents = events,
        PublicRides = rides, Returning = returning, HeldUntil = held,
    };

    [Fact]
    public void A_new_account_may_create_one_public_ride_in_its_first_24_hours_whatever_its_plans_and_events()
    {
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(2), plans: 1, events: 1), OutingKinds.Ride, Now));
        Assert.Equal(Now - TimeSpan.FromHours(2) + OutingLimits.NewAccountFor,
            OutingService.PublicBrake(Head(TimeSpan.FromHours(2), rides: 1), OutingKinds.Ride, Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(2), rides: 1), OutingKinds.Plan, Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(2), rides: 1), OutingKinds.Event, Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(25), rides: 3), OutingKinds.Ride, Now));
    }

    [Fact]
    public void Returning_and_held_accounts_create_no_public_ride()
    {
        Assert.NotNull(OutingService.PublicBrake(Head(TimeSpan.FromHours(30), returning: true), OutingKinds.Ride, Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(49), returning: true), OutingKinds.Ride, Now));
        Assert.Equal(Now.AddHours(5), OutingService.PublicBrake(Head(TimeSpan.FromDays(40), held: Now.AddHours(5)), OutingKinds.Ride, Now));
    }

    [Fact]
    public void The_head_counts_public_outings_per_kind()
    {
        var h = Head(TimeSpan.FromHours(1), plans: 1, events: 2, rides: 3);
        Assert.Equal((1, 2, 3), (h.Public(OutingKinds.Plan), h.Public(OutingKinds.Event), h.Public(OutingKinds.Ride)));
        h.SetPublic(OutingKinds.Ride, 7);
        h.SetPublic(OutingKinds.Event, 8);
        h.SetPublic(OutingKinds.Plan, 9);
        Assert.Equal((9, 8, 7), (h.PublicPlans, h.PublicEvents, h.PublicRides));
        Assert.Contains("AS \"PublicRides\"", OutingService.HeadSql);
        Assert.Contains($"t.\"Kind\" = '{OutingKinds.Ride}'", OutingService.HeadSql);
    }

    [Fact]
    public void The_daily_create_cap_counts_per_kind()
        => Assert.Contains("t.\"Kind\" = @kind", OutingService.CreatesSql);
}
