using RentNearBy.Api.Handlers;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Trips;

// Close round D1: phone booking change base, silence rules, journey resolve for three roles, list predicates.
public class TripCloseRoundD1Tests
{
    private static readonly DateOnly Start = new(2026, 11, 1);




    [Theory]
    [InlineData(TripEnquiryStatuses.Asked, true)]
    [InlineData(TripEnquiryStatuses.FareSent, true)]
    [InlineData(TripEnquiryStatuses.BookedByTraveller, false)]
    [InlineData(TripEnquiryStatuses.ConfirmedByBoth, false)]
    public void Paused_driver_closes_only_unanswered_local_leads(string status, bool closes)
    {
        var local = new TripEnquiry { Kind = TripEnquiryKinds.Taxi, TripId = Guid.NewGuid(), Day = null, Status = status };
        Assert.Equal(closes, TripSilenceRules.ClosesWhenPaused(local));
        var journeyCar = new TripEnquiry { Kind = TripEnquiryKinds.Taxi, TripId = Guid.NewGuid(), Day = 1, Status = status };
        Assert.False(TripSilenceRules.ClosesWhenPaused(journeyCar));
    }
}
