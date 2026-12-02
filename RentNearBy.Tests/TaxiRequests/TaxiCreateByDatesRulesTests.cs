using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using static RentNearBy.Tests.TaxiRequests.TaxiRequestCreateRulesTests;

namespace RentNearBy.Tests.TaxiRequests;

// 07 section 3.3: a plan taxi is keyed by calendar dates. Pickup = the arrival day, drop = the leaving day, sightseeing =
// chosen dates inside [Start, End]; rough dates answer 409 TripDatesRequired; the stale timer follows the first needed date.
public class TaxiCreateByDatesRulesTests
{
    private static DateOnly D(int offset) => Start.AddDays(offset);

    [Fact]
    public void Rough_plan_is_trip_dates_required_with_the_window()
    {
        var check = TaxiRequestCreateRules.Check(Body(), Facts(rough: true, windowMonths: 2));
        Refused(check, 409, TaxiRequestErrorTypes.TripDatesRequired);
        var data = Assert.IsType<TripDatesRequiredData>(check.Error!.Data);
        Assert.Equal(("rough", (int?)2), (data.DateMode, data.WindowMonths));
    }

    [Fact]
    public void Plan_without_dates_is_trip_dates_required()
        => Refused(TaxiRequestCreateRules.Check(Body(), Facts(rough: true)), 409, TaxiRequestErrorTypes.TripDatesRequired);

    public static IEnumerable<object[]> BadDates() =>
    [
        [Array.Empty<DateOnly>()],
        [new[] { D(-1) }],
        [new[] { D(4) }],
        [new[] { D(0), D(0) }],
        [new[] { D(0), D(1), D(2), D(3), D(0).AddDays(-1), D(1).AddDays(-2), D(3).AddDays(1) }],
    ];

    [Theory]
    [MemberData(nameof(BadDates))]
    public void Empty_duplicate_or_outside_dates_are_sightseeing_dates_invalid(DateOnly[] dates)
        => Refused(TaxiRequestCreateRules.Check(Body(dates: dates), Facts()), 400, SocialErrorTypes.SightseeingDatesInvalid);

    [Fact]
    public void Six_dates_of_a_five_night_plan_pass_and_seven_are_refused()
    {
        var six = Enumerable.Range(0, 6).Select(D).ToArray();
        Assert.Null(TaxiRequestCreateRules.Check(Body(dates: six), Facts(end: D(5))).Error);
        Assert.Equal(TaxiRequestCreateRules.MaxSightseeingDates, six.Length);
        var seven = Enumerable.Range(0, 7).Select(D).ToArray();
        Refused(TaxiRequestCreateRules.Check(Body(dates: seven), Facts(end: D(6))), 400, SocialErrorTypes.SightseeingDatesInvalid);
    }

    [Fact]
    public void Sightseeing_dates_are_stored_in_order()
        => Assert.Equal([D(1), D(2)], TaxiRequestCreateRules.Check(Body(dates: [D(2), D(1)]), Facts()).Plan!.SightseeingDates);

    [Fact]
    public void Start_today_is_allowed_and_yesterday_is_day_in_past()
    {
        Assert.Null(TaxiRequestCreateRules.Check(Body(sightseeing: false, drop: false), Facts(today: Start)).Error);
        Refused(TaxiRequestCreateRules.Check(Body(sightseeing: false, drop: false), Facts(today: Start.AddDays(1))), 409, TaxiRequestErrorTypes.DayInPast);
    }

    [Fact]
    public void Drop_on_the_leaving_day_today_is_allowed_and_after_it_is_day_in_past()
    {
        var dropOnly = Body(pickup: false, sightseeing: false, same: false, dropKey: Ramnagar);
        Assert.Null(TaxiRequestCreateRules.Check(dropOnly, Facts(today: End)).Error);
        Refused(TaxiRequestCreateRules.Check(dropOnly, Facts(today: End.AddDays(1))), 409, TaxiRequestErrorTypes.DayInPast);
    }

    [Fact]
    public void A_sightseeing_date_before_today_is_day_in_past()
        => Refused(TaxiRequestCreateRules.Check(Body(pickup: false, drop: false, dates: [D(0), D(2)]), Facts(today: D(1))), 409,
            TaxiRequestErrorTypes.DayInPast);

    [Fact]
    public void Occupied_range_by_sections()
    {
        TaxiDateRange? Range(CreateTaxiRequestDto b) => TaxiRequestCreateRules.Check(b, Facts(end: D(5))).Plan?.Occupied;

        Assert.Equal(new TaxiDateRange(D(0), D(0)), Range(Body(sightseeing: false, drop: false)));
        Assert.Equal(new TaxiDateRange(D(5), D(5)), Range(Body(pickup: false, sightseeing: false, same: false, dropKey: Ramnagar)));
        Assert.Equal(new TaxiDateRange(D(1), D(3)), Range(Body(pickup: false, drop: false, dates: [D(3), D(1)])));
        Assert.Equal(new TaxiDateRange(D(0), D(2)), Range(Body(drop: false, dates: [D(1), D(2)])));
        Assert.Equal(new TaxiDateRange(D(0), D(5)), Range(Body(dates: [D(1)])));
    }

    [Fact]
    public void Plan_request_carries_no_event_time()
        => Assert.Null(TaxiRequestCreateRules.Check(Body(), Facts()).Plan!.EventAt);

    [Fact]
    public void Stale_timer_is_due_at_midnight_ist_after_the_first_needed_date()
    {
        var due = TaxiDispatchRules.StaleDueAt(Start, null);
        Assert.Equal(new DateTime(2026, 12, 18, 18, 30, 0, DateTimeKind.Utc), due);
        Assert.Equal(Start.AddDays(1), IstTime.TodayIst(due));
    }

    [Fact]
    public void Sightseeing_only_request_is_due_after_its_first_chosen_date()
    {
        var plan = TaxiRequestCreateRules.Check(Body(pickup: false, drop: false, dates: [D(3)]), Facts()).Plan!;
        Assert.Equal(IstTime.IstMidnightUtc(D(4)), TaxiDispatchRules.StaleDueAt(plan.Occupied.From, plan.EventAt));
    }

    [Fact]
    public void Date_range_helpers()
    {
        Assert.Null(TaxiDateRange.Occupied(false, false, Start, End, []));
        Assert.Equal(new TaxiDateRange(Start, End), TaxiDateRange.Occupied(true, true, Start, End, []));
        Assert.Equal(new TaxiDateRange(D(2), D(2)), TaxiDateRange.Single(D(2)));
    }
}
