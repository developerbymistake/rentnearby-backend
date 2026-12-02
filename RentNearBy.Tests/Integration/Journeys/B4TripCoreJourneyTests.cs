using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Tests.Data;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration.Journeys;

// B4 on the real database (needs RENTNEARBY_TEST_DB): Rahul drops a city, the draft cap, Mark as booked.
public class B4TripCoreJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task AddShortlistAsync(Guid tripId, Guid seeker, string stepKey, string state = TripShortlistStates.Active)
    {
        await using var ctx = CreateContext();
        ctx.TripShortlistItems.Add(new TripShortlistItem
        {
            Id = Guid.NewGuid(), TripId = tripId, TravellerUserId = seeker, StepKey = stepKey, Kind = TripShortlistKinds.Stay,
            ListingId = Guid.NewGuid(), ListingName = "Lake View Stay", AddedAt = DateTime.UtcNow,
            ClosesAt = DateTime.UtcNow.AddDays(3), State = state,
        });
        await ctx.SaveChangesAsync();
    }



}
