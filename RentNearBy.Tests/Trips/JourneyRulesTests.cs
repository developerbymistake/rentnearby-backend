namespace RentNearBy.Tests.Trips;

public class JourneyRulesTests
{
    private static TripEnquiry E(string status, int? driverFare = null, int? agreed = null) =>
        new() { Status = status, DriverFare = driverFare, AgreedFare = agreed };

    [Theory]
    [InlineData(TripEnquiryStatuses.FareSent)]
    [InlineData(TripEnquiryStatuses.BookedByTraveller)]
    [InlineData(TripEnquiryStatuses.ConfirmedByBoth)]
    public void Answered_leads_are_free(string status) =>
        Assert.Equal(JourneyLegStatuses.Free, JourneyRules.LegStatusOf(E(status, 5000)));

    [Theory]
    [InlineData(TripEnquiryStatuses.NotAvailable)]
    [InlineData(TripEnquiryStatuses.Failed)]
    public void Denied_leads_are_not_free(string status) =>
        Assert.Equal(JourneyLegStatuses.NotFree, JourneyRules.LegStatusOf(E(status)));

    [Fact]
    public void Asked_is_no_answer() =>
        Assert.Equal(JourneyLegStatuses.NoAnswer, JourneyRules.LegStatusOf(E(TripEnquiryStatuses.Asked)));

    [Theory]
    [InlineData(TripEnquiryStatuses.Expired)]
    [InlineData(TripEnquiryStatuses.Closed)]
    [InlineData(TripEnquiryStatuses.CancelledByTraveller)]
    [InlineData(TripEnquiryStatuses.CancelledByOwner)]
    public void Ended_leads_are_unknown(string status) =>
        Assert.Equal(JourneyLegStatuses.Unknown, JourneyRules.LegStatusOf(E(status)));

    [Fact]
    public void Limits_match_the_contract()
    {
        Assert.Equal(20, JourneyRules.MaxLive);
        Assert.Equal(3, JourneyRules.MaxLegs);
        Assert.Equal(2, JourneyRules.Backups);
        Assert.Equal(30, JourneyRules.RefreshPerWindow);
    }

    [Fact]
    public void Dedupe_keys_fit_the_push_log_column()
    {
        var j = Guid.NewGuid();
        var t = Guid.NewGuid();
        Assert.True(JourneyRules.PausedKey(j, t).Length <= 80);
        Assert.True(JourneyRules.BackKey(j, t, new DateOnly(2026, 11, 1)).Length <= 80);
        Assert.True(JourneyRules.EveKey(j).Length <= 80);
    }

    [Fact]
    public void Dedupe_keys_are_distinct_per_event()
    {
        var j = Guid.NewGuid();
        var t = Guid.NewGuid();
        Assert.NotEqual(JourneyRules.PausedKey(j, t), JourneyRules.BackKey(j, t, new DateOnly(2026, 11, 1)));
        Assert.NotEqual(JourneyRules.BackKey(j, t, new DateOnly(2026, 11, 1)), JourneyRules.BackKey(j, t, new DateOnly(2026, 11, 2)));
        Assert.Equal(JourneyRules.PausedKey(j, t), JourneyRules.PausedKey(j, t));
    }

    [Fact]
    public void Eve_key_is_unchanged()
    {
        var j = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Assert.Equal("jrn:e:11111111222233334444555555555555", JourneyRules.EveKey(j));
    }

    private static SavedJourney WatchedJourney(DateOnly date, Guid? tripId, Guid driver) => new()
    {
        Id = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        TripId = tripId,
        FromName = "Haridwar",
        ToName = "Badrinath",
        TravelDate = date,
        Legs = { new SavedJourneyLeg { LegIndex = 1, FromName = "Haridwar", ToName = "Badrinath", DriverTaxiId = driver, DriverAvailable = true } },
    };

    private static JourneyTaxiInfo Taxi(Guid id, bool isPublic) =>
        new(id, Guid.NewGuid(), "Sunil", "Innova", 7, null, null, "new", null, null, isPublic);

    // The journey pushes were removed (2026-12-04, the app has no journey screen): the watch pass only keeps leg state.
    [Fact]
    public void Watch_marks_a_leg_whose_driver_went_off_and_back_without_any_push()
    {
        var now = new DateTime(2026, 11, 5, 13, 0, 0, DateTimeKind.Utc);
        var driver = Guid.NewGuid();
        var journey = WatchedJourney(new DateOnly(2026, 11, 6), null, driver);
        var off = new Dictionary<Guid, JourneyTaxiInfo> { [driver] = Taxi(driver, false) };
        var on = new Dictionary<Guid, JourneyTaxiInfo> { [driver] = Taxi(driver, true) };

        Assert.False(RentNearBy.Infrastructure.Services.JourneyWatchService.Evaluate(journey, on, now));
        Assert.True(RentNearBy.Infrastructure.Services.JourneyWatchService.Evaluate(journey, off, now));
        Assert.False(journey.Legs.Single().DriverAvailable);
        Assert.Equal(now, journey.Legs.Single().UpdatedAt);
        Assert.True(RentNearBy.Infrastructure.Services.JourneyWatchService.Evaluate(journey, on, now));
        Assert.True(journey.Legs.Single().DriverAvailable);
    }
}
