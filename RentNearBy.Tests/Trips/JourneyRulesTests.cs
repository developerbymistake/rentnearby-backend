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
        Assert.Equal(3, JourneyRules.MaxLegs);
    }
}
