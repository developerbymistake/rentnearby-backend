using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Repositories;

namespace RentNearBy.Tests.TaxiRequests;

// Blocker 16.3 item 7: auto-complete and Complete see the taxi request tables, not only TripEnquiries.
public class TripAutoCompleteTests
{
    private static readonly DateOnly Start = new(2026, 11, 1);
    private static readonly Guid RequestId = Guid.Parse("3f9a6c2d-1b7e-4f0a-8c55-2e7d9b4a6101");


    private static TripTaxiBookingSummary Booking(string status)
        => new(Guid.NewGuid(), status, Start, Start.AddDays(2), "Pradeep Bisht", "Innova", 7, "Nainital");

    private static TripTaxiRequestSummary Request(string state, TripTaxiBookingSummary? booking = null)
        => new(RequestId, state, RequestViews.Finding, 4, booking);






    [Theory]
    [InlineData(RequestStates.Open, PlanLockReasons.TaxiRequestActive, TripCompleteRules.TaxiRequestOpenMessage)]
    [InlineData(RequestStates.Selected, PlanLockReasons.TaxiRequestActive, TripCompleteRules.TaxiRequestOpenMessage)]
    [InlineData(RequestStates.Booked, PlanLockReasons.TaxiBookingActive, TripCompleteRules.TaxiBookingOpenMessage)]
    [InlineData(RequestStates.InProgress, PlanLockReasons.TaxiBookingActive, TripCompleteRules.TaxiBookingOpenMessage)]
    public void Manual_complete_is_refused_while_the_request_is_active(string state, string reason, string message)
    {
        var refusal = TripCompleteRules.TaxiRefusal(Request(state));
        Assert.NotNull(refusal);
        Assert.Equal(409, refusal!.StatusCode);
        Assert.Equal(TaxiRequestErrorTypes.PlanLocked, refusal.ErrorType);
        Assert.Equal(message, refusal.Message);
        Assert.Equal(reason, refusal.Data!.Reason);
        Assert.Equal(RequestId, refusal.Data.RequestId);
    }

    [Theory]
    [InlineData(RequestStates.Completed)]
    [InlineData(RequestStates.Cancelled)]
    [InlineData(RequestStates.Expired)]
    public void Manual_complete_is_not_refused_for_an_ended_request(string state)
    {
        Assert.Null(TripCompleteRules.TaxiRefusal(Request(state)));
        Assert.Null(TripCompleteRules.TaxiRefusal(null));
    }

}
