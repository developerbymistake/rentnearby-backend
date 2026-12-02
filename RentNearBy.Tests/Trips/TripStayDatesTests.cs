using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Trips;

// 07 section 3.6: a stay ask is keyed by (plan, checkIn, checkOut). Order: event -> rough -> outside the trip -> past.
public class TripStayDatesTests
{
    private static readonly DateOnly Start = new(2026, 12, 6);
    private static readonly DateOnly End = new(2026, 12, 8);
    private static readonly DateOnly Today = new(2026, 12, 1);

    private static TripStayFacts Plan(string mode = OutingDateModes.Exact) => new(OutingKinds.Plan, mode, Start, End, null);

    [Fact]
    public void The_whole_plan_window_passes()
        => Assert.Null(TripStayDates.Check(Plan(), Start, End, Today));

    [Fact]
    public void One_night_inside_passes()
        => Assert.Null(TripStayDates.Check(Plan(), Start.AddDays(1), End, Today));

    [Fact]
    public void An_event_has_no_stay()
        => Assert.Equal(new TripStayDateError(409, SocialErrorTypes.StayNotForEvents),
            TripStayDates.Check(new TripStayFacts(OutingKinds.Event, null, Start, Start, null), Start, Start.AddDays(1), Today));

    [Fact]
    public void A_rough_plan_needs_exact_dates_first()
        => Assert.Equal(new TripStayDateError(409, SocialErrorTypes.TripDatesRequired),
            TripStayDates.Check(new TripStayFacts(OutingKinds.Plan, OutingDateModes.Rough, null, null, 2), Start, End, Today));

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 3)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    public void Nights_outside_the_plan_or_an_empty_range_are_refused(int inOffset, int outOffset)
        => Assert.Equal(new TripStayDateError(400, SocialErrorTypes.StayDatesOutsideTrip),
            TripStayDates.Check(Plan(), Start.AddDays(inOffset), Start.AddDays(outOffset), Today));

    [Fact]
    public void More_than_five_nights_are_refused()
    {
        var facts = new TripStayFacts(OutingKinds.Plan, OutingDateModes.Exact, Start, Start.AddDays(6), null);
        Assert.Equal(SocialErrorTypes.StayDatesOutsideTrip, TripStayDates.Check(facts, Start, Start.AddDays(6), Today)!.Type);
        Assert.Null(TripStayDates.Check(facts, Start, Start.AddDays(5), Today));
    }

    [Fact]
    public void A_check_in_before_today_is_day_in_past_and_today_passes()
    {
        Assert.Equal(new TripStayDateError(409, SocialErrorTypes.DayInPast), TripStayDates.Check(Plan(), Start, End, Start.AddDays(1)));
        Assert.Null(TripStayDates.Check(Plan(), Start.AddDays(1), End, Start.AddDays(1)));
    }

    [Fact]
    public void Window_trims_past_nights_and_ends_on_the_leaving_day()
    {
        Assert.Equal((Start, End), TripStayDates.Window(Start, End, Today));
        Assert.Equal((Start.AddDays(1), End), TripStayDates.Window(Start, End, Start.AddDays(1)));
        Assert.Null(TripStayDates.Window(Start, End, End));
    }

    [Fact]
    public void The_one_stay_step_key()
    {
        Assert.True(TripStayDates.IsStepKey("stay"));
        Assert.False(TripStayDates.IsStepKey("stay:1"));
        Assert.False(TripStayDates.IsStepKey(null));
    }
}
