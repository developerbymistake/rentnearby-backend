using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration.Journeys;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration;

// Written for a real PostgreSQL (Category=Integration): skipped without one. Bulk enquiry, idempotent replay, shortlist cap and mark-booked.
[Trait("Category", "Integration")]
public class TripBulkEnquiryIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static async Task<IResult> PutAsync(JourneyHarness h, Guid tripId, Guid caller, string step, Guid listing, string name = "Hill View")
    {
        await using var s = h.NewScope();
        return await TripShortlistHandlers.Add(tripId, step, listing, new AddShortlistRequest { Kind = "Stay", Name = name },
            new AddShortlistRequestValidator(), Principal(caller), s.Uow, s.Db);
    }






}
