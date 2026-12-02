using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using TravelRules = RentNearBy.Core.Models.Outings.TripTravelRules;

namespace RentNearBy.Tests.Trips;

// PUT /trips/{id}/travel (07 3.1 + LANES BE-6 final fix): rough -> exact, exact -> exact, rough months change; exact -> rough
// refused; an event takes people only; adults 1..12, children 0..11, 12 in all.
public class TripTravelRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = IstTime.TodayIst(Now);

    private static TripTravelFacts Rough() => new(OutingKinds.Plan, OutingDateModes.Rough, null, null, 2, Today.AddMonths(2), null,
        OutingClock.EndsAtRough(Today.AddMonths(2)), null, null);

    private static TripTravelFacts Exact() => new(OutingKinds.Plan, OutingDateModes.Exact, Today.AddDays(5), Today.AddDays(7), null, null, null,
        OutingClock.EndsAtExact(Today.AddDays(7)), 2, 0);

    private static TripTravelFacts Event() => new(OutingKinds.Event, null, Today.AddDays(3), Today.AddDays(3), null, null, Now.AddDays(3),
        OutingClock.EndsAtEvent(Now.AddDays(3)), null, null);

    private static TravelRequest Exact(DateOnly start, DateOnly end, int adults = 2, int children = 1) => new()
    {
        When = new WhenRequest { Mode = "exact", StartDate = start, EndDate = end }, Adults = adults, Children = children, Version = 1,
    };

    [Fact]
    public void Rough_to_exact_writes_the_dates_and_the_end()
    {
        var d = TravelRules.Check(Exact(Today.AddDays(5), Today.AddDays(7)), Rough(), Today, Now);
        Assert.Null(d.ErrorType);
        var w = d.Write!;
        Assert.Equal((OutingDateModes.Exact, (DateOnly?)Today.AddDays(5), (DateOnly?)Today.AddDays(7)), (w.DateMode, w.Start, w.End));
        Assert.Null(w.WindowMonths);
        Assert.Null(w.WindowUntil);
        Assert.Equal(OutingClock.EndsAtExact(Today.AddDays(7)), w.EndsAt);
        Assert.Equal(((short)2, (short)1), (w.Adults, w.Children));
    }

    [Fact]
    public void Exact_to_exact_moves_the_dates()
        => Assert.Equal(Today.AddDays(9), TravelRules.Check(Exact(Today.AddDays(8), Today.AddDays(9)), Exact(), Today, Now).Write!.End);

    [Fact]
    public void Exact_to_rough_is_refused()
        => Assert.Equal(SocialErrorTypes.TripDatesInvalid, TravelRules.Check(new TravelRequest
        {
            When = new WhenRequest { Mode = "rough", Months = 3 }, Adults = 2, Version = 1,
        }, Exact(), Today, Now).ErrorType);

    [Fact]
    public void A_rough_months_change_counts_the_window_from_today()
    {
        var w = TravelRules.Check(new TravelRequest { When = new WhenRequest { Mode = "rough", Months = 3 }, Adults = 2, Version = 1 },
            Rough(), Today, Now).Write!;
        Assert.Equal(((short?)3, (DateOnly?)OutingClock.WindowUntil(Now, 3)), (w.WindowMonths, w.WindowUntil));
        Assert.Equal(OutingDateModes.Rough, w.DateMode);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(3, 2)]
    [InlineData(366, 367)]
    public void Past_reversed_or_too_far_dates_are_trip_dates_invalid(int start, int end)
        => Assert.Equal(SocialErrorTypes.TripDatesInvalid,
            TravelRules.Check(Exact(Today.AddDays(start), Today.AddDays(end)), Rough(), Today, Now).ErrorType);

    [Fact]
    public void Six_nights_are_trip_too_long_and_five_pass()
    {
        Assert.Equal(SocialErrorTypes.TripTooLong, TravelRules.Check(Exact(Today, Today.AddDays(6)), Rough(), Today, Now).ErrorType);
        Assert.Null(TravelRules.Check(Exact(Today, Today.AddDays(5)), Rough(), Today, Now).ErrorType);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, -1)]
    [InlineData(13, 0)]
    [InlineData(1, 12)]
    [InlineData(6, 7)]
    public void People_out_of_bounds_are_people_invalid(int adults, int children)
        => Assert.Equal(SocialErrorTypes.PeopleInvalid,
            TravelRules.Check(Exact(Today.AddDays(5), Today.AddDays(7), adults, children), Rough(), Today, Now).ErrorType);

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 11)]
    [InlineData(12, 0)]
    public void People_at_the_bounds_pass(int adults, int children)
        => Assert.True(TravelRules.PeopleValid(adults, children));

    [Fact]
    public void An_event_takes_people_only()
    {
        Assert.Equal(SocialErrorTypes.InvalidPlan, TravelRules.Check(Exact(Today.AddDays(3), Today.AddDays(3)), Event(), Today, Now).ErrorType);
        var w = TravelRules.Check(new TravelRequest { Adults = 4, Children = 0, Version = 1 }, Event(), Today, Now).Write!;
        Assert.Equal(((short)4, (short)0), (w.Adults, w.Children));
        Assert.Null(w.DateMode);
        Assert.Equal(Event().EndsAt, w.EndsAt);
    }

    [Fact]
    public void People_only_keeps_the_plan_dates_and_the_same_write_is_no_change()
    {
        var facts = Exact();
        var w = TravelRules.Check(new TravelRequest { Adults = 2, Children = 0, Version = 1 }, facts, Today, Now).Write!;
        Assert.True(w.SameAs(facts));
        Assert.False(TravelRules.Check(new TravelRequest { Adults = 3, Children = 0, Version = 1 }, facts, Today, Now).Write!.SameAs(facts));
    }

    [Fact]
    public void The_party_default_is_the_going_count_as_adults()
    {
        Assert.Equal(((short)1, (short)0), TravelRules.GoingDefault(0));
        Assert.Equal(((short)3, (short)0), TravelRules.GoingDefault(3));
        Assert.Equal(((short)12, (short)0), TravelRules.GoingDefault(40));
    }

    [Fact]
    public void Unknown_mode_is_invalid_plan()
        => Assert.Equal(SocialErrorTypes.InvalidPlan, TravelRules.Check(new TravelRequest
        {
            When = new WhenRequest { Mode = "soon" }, Adults = 2, Version = 1,
        }, Rough(), Today, Now).ErrorType);
}
