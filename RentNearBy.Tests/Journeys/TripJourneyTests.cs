using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Journeys;

// Real traveller journeys and the adversarial test per fixed loophole (JOURNEY_INTEGRITY.md section 4).
// Real handlers on PostgreSQL (RENTNEARBY_TEST_DB with PostGIS); skipped without it.
public class TripJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{
    private const long CityA = 210000001;
    private const long CityB = 210000002;

    private static string? ErrorTypeOf(IResult r) => (((IValueHttpResult)r).Value as ApiResponse<object>)?.Error?.Type;

    private static SendTripOfferRequest Offer(JourneyHarness h, int nights = 2, int night1 = 0) => new()
    {
        CheckIn = h.Start.AddDays(night1), CheckOut = h.Start.AddDays(night1 + nights),
        Lines = [new TripOfferLine { RoomName = "Deluxe", Units = 1, Guests = 2, PricePerNight = 2000 }],
    };

    private static async Task<IResult> ShortlistAddAsync(JourneyHarness h, Guid trip, Guid seeker, string step, Guid listing, string kind = TripShortlistKinds.Stay)
    {
        await using var s = h.NewScope();
        return await TripShortlistHandlers.Add(trip, step, listing, new AddShortlistRequest { Kind = kind, Name = "Lake View Stay" },
            new AddShortlistRequestValidator(), Principal(seeker), s.Uow, s.Db);
    }

    private static async Task<IResult> ShortlistCloseAsync(JourneyHarness h, Guid trip, Guid seeker, string step, string reason)
    {
        await using var s = h.NewScope();
        return await TripShortlistHandlers.Close(trip, step, new CloseShortlistRequest { Reason = reason },
            new CloseShortlistRequestValidator(), Principal(seeker), s.Uow, s.Db);
    }

    // ---------- real traveller journeys ----------





    // ---------- B3 / M4 / M6 / M8 (lifecycle) ----------





    // ---------- M1 / M2 / B6 (send gate) ----------









    // ---------- M3 / B7 / m11 / m13 (after Completed, take-down, guest cancel) ----------






}
