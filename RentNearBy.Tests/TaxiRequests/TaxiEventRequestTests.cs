using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// 07 D8, D9, D18: an event taxi is pickup + car only; drop = the event place; date and time from the event; refused under
// 60 minutes before the event; stale at the event time; the ring shows the event time and place.
public class TaxiEventRequestTests
{
    private const long City = 632970, Kathgodam = 6377270;
    // 7 Dec 2026, 6:00 PM IST.
    private static readonly DateTime EventAtUtc = new(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);

    private static TaxiCreateFacts Facts(DateTime nowUtc, int cityDrivers = 5, DateTime? eventAt = null, int travellers = 3)
        => new(OutingKinds.Event, null, null, false, null, false, IstTime.TodayIst(nowUtc), nowUtc, City, [Kathgodam], [], cityDrivers,
            travellers, eventAt ?? EventAtUtc);

    private static CreateTaxiRequestDto Body(bool pickup = true, bool sightseeing = false, bool drop = false) => new()
    {
        ClientRequestId = Guid.NewGuid(),
        Pickup = new CreateTaxiPickupDto { On = pickup, CityKey = pickup ? Kathgodam : null },
        Sightseeing = new CreateTaxiSightseeingDto { On = sightseeing, Dates = sightseeing ? [new DateOnly(2026, 12, 7)] : [] },
        Drop = new CreateTaxiDropDto { On = drop, SameAsPickup = drop },
        Seats = 4,
    };

    [Fact]
    public void Event_with_pickup_matches_routes_from_the_hub_into_the_city()
    {
        var plan = TaxiRequestCreateRules.Check(Body(), Facts(EventAtUtc.AddHours(-5))).Plan!;
        Assert.Equal((Kathgodam, City, (long?)Kathgodam), (plan.DispatchCityKey, plan.MatchToCityKey, plan.MatchFromCityKey));
        Assert.Equal(TaxiDateRange.Single(new DateOnly(2026, 12, 7)), plan.Occupied);
        Assert.Equal(EventAtUtc, plan.EventAt);
        Assert.Empty(plan.SightseeingDates);
    }

    [Fact]
    public void Event_without_pickup_is_an_in_city_ride_from_the_city_pool()
    {
        var plan = TaxiRequestCreateRules.Check(Body(pickup: false), Facts(EventAtUtc.AddHours(-5))).Plan!;
        Assert.Equal((City, City, (long?)null), (plan.DispatchCityKey, plan.MatchToCityKey, plan.MatchFromCityKey));
        TaxiRequestCreateRulesTests.Refused(TaxiRequestCreateRules.Check(Body(pickup: false), Facts(EventAtUtc.AddHours(-5), cityDrivers: 0)),
            409, TaxiRequestErrorTypes.NoDriversNearHere);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Sightseeing_or_drop_on_an_event_is_event_taxi_shape(bool sightseeing, bool drop)
        => TaxiRequestCreateRulesTests.Refused(TaxiRequestCreateRules.Check(Body(sightseeing: sightseeing, drop: drop), Facts(EventAtUtc.AddHours(-5))),
            400, SocialErrorTypes.EventTaxiShape);

    [Fact]
    public void Sixty_minutes_before_passes_and_fifty_nine_is_event_too_soon()
    {
        Assert.Null(TaxiRequestCreateRules.Check(Body(), Facts(EventAtUtc.AddMinutes(-60))).Error);
        TaxiRequestCreateRulesTests.Refused(TaxiRequestCreateRules.Check(Body(), Facts(EventAtUtc.AddMinutes(-59))), 409, SocialErrorTypes.EventTooSoon);
    }

    [Fact]
    public void An_event_that_started_is_day_in_past()
        => TaxiRequestCreateRulesTests.Refused(TaxiRequestCreateRules.Check(Body(), Facts(EventAtUtc.AddMinutes(1))), 409, TaxiRequestErrorTypes.DayInPast);

    [Fact]
    public void Stale_due_is_the_event_time_when_earlier_than_midnight()
    {
        var day = new DateOnly(2026, 12, 7);
        Assert.Equal(EventAtUtc, TaxiDispatchRules.StaleDueAt(day, EventAtUtc));
        Assert.Equal(IstTime.IstMidnightUtc(day.AddDays(1)), TaxiDispatchRules.StaleDueAt(day, null));
        Assert.Empty(TaxiDispatchRules.ChooseReminderTimes(EventAtUtc.AddMinutes(-90), day, EventAtUtc));
    }

    [Fact]
    public void Ring_lines_show_the_event_time_and_place()
    {
        var ring = new TaxiRingSnapshot(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 7), "Kathgodam", ["Nainital"], true, false, true, 4, 3,
            EventAtUtc, "Tallital Boat Club");
        var data = TaxiRingPayload.Build(Guid.NewGuid(), Guid.NewGuid(), EventAtUtc.AddHours(-5), EventAtUtc.AddHours(-5), 0, "t", ring, Guid.NewGuid());
        Assert.Equal("Mon 7 Dec, 6:00 PM", data["line1"]);
        Assert.Equal("Kathgodam to Tallital Boat Club", data["line2"]);
        Assert.False(data.ContainsKey("sightseeingDays"));
        Assert.Equal("Nainital to Tallital Boat Club", TaxiRingPayload.EventRouteLine("Nainital", "Tallital Boat Club"));
        Assert.Equal("Nainital", TaxiRingPayload.EventRouteLine("Nainital", "nainital"));
    }

    [Fact]
    public void Event_snapshot_drops_at_the_place_with_the_time_and_has_no_days()
    {
        var s = TaxiTripSnapshot.Build(new TaxiSnapshotInput("Boat race", OutingKinds.Event, "Nainital", new DateOnly(2026, 12, 7),
            new DateOnly(2026, 12, 7), 3, 0, EventAtUtc, "Tallital Boat Club", true, "Kathgodam", false, false, null, [],
            new OutingPlaces([new OutingPlace("s1", "Naini Lake", "lake", 0, 0, null, null)], false)));
        Assert.Equal(OutingKinds.WireEvent, s.Kind);
        Assert.Empty(s.Days);
        Assert.Empty(s.Places);
        Assert.Equal(("Tallital Boat Club", true, new TimeOnly(18, 0)), (s.Drop!.Name, s.Drop.EventPlace, s.Drop.Time!.Value));
        Assert.Equal("Kathgodam", s.Pickup!.Name);
        var ring = s.ToRing(TaxiDateRange.Single(new DateOnly(2026, 12, 7)), true, false, true, 4, 3);
        Assert.Equal(("Tallital Boat Club", (DateTime?)EventAtUtc), (ring.EventPlace, ring.EventAt));
    }
}
