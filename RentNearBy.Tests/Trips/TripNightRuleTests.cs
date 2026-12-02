namespace RentNearBy.Tests.Trips;

// 07 D2: StartDate = arrival day, EndDate = leaving day; nights = End - Start; check-out at the latest on the leaving day.
// SendOffer, RevisedOffer, AcceptChange and ChangeRequest all check dates through TripDateRules.InsideTrip.
public class TripNightRuleTests
{
    private static readonly DateOnly Start = new(2026, 11, 1);
    private static readonly DateOnly End = new(2026, 11, 4);

    private static DateOnly D(int day) => new(2026, 11, day);

    [Fact]
    public void CheckOutLimit_is_the_leaving_day()
        => Assert.Equal(End, TripDateRules.CheckOutLimit(End));

    [Theory]
    [InlineData(1, 4)]
    [InlineData(3, 4)]
    [InlineData(1, 2)]
    public void Nights_inside_the_plan_are_inside(int checkIn, int checkOut)
        => Assert.True(TripDateRules.InsideTrip(Start, End, D(checkIn), D(checkOut)));

    [Theory]
    [InlineData(3, 5)]
    [InlineData(4, 5)]
    public void Check_out_after_the_leaving_day_is_outside(int checkIn, int checkOut)
        => Assert.False(TripDateRules.InsideTrip(Start, End, D(checkIn), D(checkOut)));

    [Fact]
    public void Check_in_before_the_start_is_outside()
        => Assert.False(TripDateRules.InsideTrip(Start, End, new DateOnly(2026, 10, 31), D(2)));

    [Fact]
    public void An_empty_range_is_outside()
        => Assert.False(TripDateRules.InsideTrip(Start, End, D(2), D(2)));

    [Fact]
    public void A_same_day_plan_has_no_night()
        => Assert.False(TripDateRules.InsideTrip(Start, Start, Start, D(2)));

    [Fact]
    public void Outside_message_names_the_check_out_rule()
        => Assert.Equal("Offer dates must be inside the trip (check-out on the leaving day at the latest).", TripDateRules.OutsideTripMessage);

    // Owner list: a confirmed booking whose check-out has passed lists under closed.
    [Theory]
    [InlineData("ConfirmedByBoth", 5, "confirmed")]
    [InlineData("ConfirmedByBoth", 4, "confirmed")]
    [InlineData("ConfirmedByBoth", 3, "closed")]
    [InlineData("Countered", 3, "new")]
    [InlineData("Asked", 3, "new")]
    [InlineData("Offered", 3, "offered")]
    [InlineData("Expired", 9, "closed")]
    public void Owner_bucket_moves_ended_confirmed_rows_to_closed(string status, int checkOutDay, string bucket)
        => Assert.Equal(bucket, TripOwnerBuckets.Of(status, D(checkOutDay), D(4)));

    [Fact]
    public void Owner_bucket_without_check_out_stays_confirmed()
        => Assert.Equal(TripOwnerBuckets.Confirmed, TripOwnerBuckets.Of(TripEnquiryStatuses.ConfirmedByBoth, null, D(4)));

    // ---- Change a confirmed stay: replacing one night of a booking keeps the other night booked

    private static TripEnquiry StayRow(string status, int fromDay, int toDay, int? total = null) => new()
    {
        Id = Guid.NewGuid(),
        TripId = Guid.NewGuid(),
        Kind = TripEnquiryKinds.Stay,
        Status = status,
        Day = (short)fromDay,
        CheckIn = D(fromDay),
        CheckOut = D(toDay + 1),
        AgreedTotal = total,
    };

    [Fact]
    public void Replace_one_night_of_a_two_night_booking_keeps_the_other_night()
    {
        var booked = StayRow(TripEnquiryStatuses.ConfirmedByBoth, 1, 2, total: 4000);
        var split = TripReplaceSplit.Plan(booked, D(2), D(3), Guid.NewGuid(), DateTime.UtcNow);

        Assert.Same(booked, split.Kept);
        Assert.Equal(TripEnquiryStatuses.ConfirmedByBoth, split.Kept!.Status);
        Assert.Equal(D(1), split.Kept.CheckIn);
        Assert.Equal(D(2), split.Kept.CheckOut);
        Assert.Equal(TripEnquiryStatuses.CancelledByTraveller, split.Cancelled.Status);
        Assert.Equal(D(2), split.Cancelled.CheckIn);
        Assert.Equal(D(3), split.Cancelled.CheckOut);
        Assert.Equal(4000, split.Kept.AgreedTotal + split.Cancelled.AgreedTotal);
    }

    [Fact]
    public void A_stay_row_past_the_leaving_day_is_outside()
    {
        var stay = StayRow(TripEnquiryStatuses.Asked, 4, 4);
        Assert.True(TripDateRules.RowOutsideWindow(stay, Start, End));
    }
}
