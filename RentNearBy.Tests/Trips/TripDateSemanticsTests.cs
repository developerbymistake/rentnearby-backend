using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.TaxiRequests;
using static RentNearBy.Tests.TaxiRequests.TaxiRequestCreateRulesTests;

namespace RentNearBy.Tests.Trips;

// 07 D2 / R1: one date contract for plan, taxi and stay. StartDate = arrival day, EndDate = leaving day (both inclusive for
// taxi days); nights = End - Start; taxi days = End - Start + 1; the stay window is [Start, End].
public class TripDateSemanticsTests
{
    private static readonly DateOnly Arrive = new(2026, 12, 6);
    private static readonly DateOnly Leave = new(2026, 12, 8);

    [Fact]
    public void Two_nights_from_dec_6_to_dec_8()
    {
        Assert.Equal(2, OutingClock.Nights(Arrive, Leave));
        Assert.Equal(2, TripStayDates.Nights(Arrive, Leave));
    }

    [Fact]
    public void Three_taxi_days_from_dec_6_to_dec_8()
    {
        var check = TaxiRequestCreateRules.Check(Body(dates: [Arrive, Arrive.AddDays(1), Leave]), Facts(start: Arrive, end: Leave, today: Arrive.AddDays(-5)));
        Assert.Null(check.Error);
        var plan = check.Plan!;
        Assert.Equal(3, plan.Occupied.Days);
        Assert.Equal([Arrive, Arrive.AddDays(1), Leave], plan.SightseeingDates);
        Assert.Equal((Arrive, Leave), (plan.Occupied.From, plan.Occupied.To));
    }

    [Fact]
    public void The_stay_window_checks_out_on_the_leaving_day()
    {
        Assert.True(TripStayDates.Inside(Arrive, Leave, Arrive, Leave));
        Assert.False(TripStayDates.Inside(Arrive, Leave, Arrive, Leave.AddDays(1)));
        Assert.True(TripDateRules.InsideTrip(Arrive, Leave, Arrive, Leave));
    }

    [Fact]
    public void Five_nights_is_the_most_and_six_dates_the_most_taxi_days()
    {
        Assert.Equal(5, OutingLimits.MaxNights);
        Assert.Equal(OutingLimits.MaxNights + 1, TaxiRequestCreateRules.MaxSightseeingDates);
    }
}
