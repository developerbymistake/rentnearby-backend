using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Trips;

// POST /trips/enquiries/{id}/share-details on PostgreSQL (RENTNEARBY_TEST_DB); skipped without it.
public class TripShareDetailsTests(TestDatabase db) : IntegrationTestBase(db)
{
    private const long City = 210000001;

    private static string? ErrorTypeOf(IResult r) => (((IValueHttpResult)r).Value as ApiResponse<object>)?.Error?.Type;

    private static async Task<IResult> ShareAsync(JourneyHarness h, Guid enquiryId, Guid callerId)
    {
        await using var s = h.NewScope();
        return await TripOwnerHandlers.ShareDetails(enquiryId, Principal(callerId), s.Uow, s.Db, h.RateLimit, h.Chat, s.Http);
    }

}
