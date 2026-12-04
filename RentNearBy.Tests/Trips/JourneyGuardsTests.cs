using RentNearBy.Api.Handlers;
using RentNearBy.Core.Models;

namespace RentNearBy.Tests.Trips;

public class JourneyGuardsTests
{
    private static readonly DateOnly Today = new(2026, 11, 12);

    [Fact]
    public void Open_cap_is_three_per_leg()
    {
        Assert.True(JourneyGuards.LegHasRoom(2, 0));
        Assert.False(JourneyGuards.LegHasRoom(2, 1));
        Assert.False(JourneyGuards.LegHasRoom(3, 0));
    }

    [Fact]
    public void Ask_date_must_be_the_journey_date() =>
        Assert.False(JourneyGuards.AskDateMatches(Today, Today.AddDays(1)));

    [Fact]
    public void Fare_on_an_expired_lead_is_refused_in_both_branches_and_a_live_one_passes()
    {
        var now = new DateTime(2026, 11, 12, 10, 0, 0, DateTimeKind.Utc);
        Assert.False(JourneyGuards.FareAllowed(TripEnquiryStatuses.FareSent, now.AddMinutes(-1), now));
        Assert.False(JourneyGuards.FareAllowed(TripEnquiryStatuses.Asked, now.AddMinutes(-1), now));
        Assert.True(JourneyGuards.FareAllowed(TripEnquiryStatuses.FareSent, now.AddHours(2), now));
        Assert.True(JourneyGuards.FareAllowed(TripEnquiryStatuses.Asked, now.AddHours(2), now));
        Assert.False(JourneyGuards.FareAllowed(TripEnquiryStatuses.Closed, now.AddHours(2), now));
    }
}
