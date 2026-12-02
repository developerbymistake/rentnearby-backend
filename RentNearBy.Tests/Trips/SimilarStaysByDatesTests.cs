using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Trips;

// GET /trips/{id}/steps/stay/similar-stays by dates on PostgreSQL (Category=Integration, skipped without one): the date
// refusals, and the reference taken from the step's latest stay ask with its per-night price.
[Trait("Category", "Integration")]
public class SimilarStaysByDatesTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static string? TypeOf(IResult r) => (((IValueHttpResult)r).Value as ApiResponse<object>)?.Error?.Type;

    [IntegrationFact]
    public async Task An_event_and_rough_dates_and_dates_outside_the_plan_are_refused()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var resolver = new OneCityResolver();

        var onEvent = await h.SimilarStaysAsync(await h.AddEventAsync(seeker), seeker, resolver);
        Assert.Equal((409, SocialErrorTypes.StayNotForEvents), (StatusOf(onEvent), TypeOf(onEvent)));

        var rough = await h.SimilarStaysAsync(await h.AddRoughPlanAsync(seeker), seeker, resolver);
        Assert.Equal((409, SocialErrorTypes.TripDatesRequired), (StatusOf(rough), TypeOf(rough)));

        var plan = await h.AddPlanAsync(seeker, 3);
        var outside = await h.SimilarStaysAsync(plan, seeker, resolver, checkIn: h.Start, checkOut: h.Start.AddDays(3));
        Assert.Equal((400, SocialErrorTypes.StayDatesOutsideTrip), (StatusOf(outside), TypeOf(outside)));
    }

    [IntegrationFact]
    public async Task The_latest_stay_ask_of_the_step_is_the_reference_and_takes_a_place()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var stay = await h.AddStayAsync(await h.AddStayOwnerAsync());
        var trip = await h.AddPlanAsync(seeker, 3);
        var resolver = new OneCityResolver();

        var before = await h.SimilarStaysAsync(trip, seeker, resolver);
        Assert.Equal(200, StatusOf(before));
        Assert.Null(DataOf<SimilarStaysDto>(before).Reference!.ListingId);

        var ask = await h.AskAsync(trip, seeker, new CreateTripEnquiryRequest
        {
            Kind = TripEnquiryKinds.Stay, CheckIn = h.Start, CheckOut = h.Start.AddDays(2), ListingIds = [stay],
        });
        Assert.Equal(201, StatusOf(ask));
        var id = Assert.Single(DataOf<TripEnquiryBatchDto>(ask).Items).Id;
        await using (var w = Db.CreateContext())
            await w.TripEnquiries.Where(e => e.Id == id).ExecuteUpdateAsync(e => e
                .SetProperty(x => x.StepKey, TripStayDates.StepKey).SetProperty(x => x.ListedStayTotal, 6000));

        var after = await h.SimilarStaysAsync(trip, seeker, resolver, checkIn: h.Start, checkOut: h.Start.AddDays(2));
        Assert.Equal(200, StatusOf(after));
        var dto = DataOf<SimilarStaysDto>(after);
        Assert.Equal((stay, (int?)3000, (Guid?)h.StayTypeId), (dto.Reference!.ListingId!.Value, dto.Reference.PricePerNight, dto.Reference.StayTypeId));
        Assert.Equal(DataOf<SimilarStaysDto>(before).Free - 1, dto.Free);
        Assert.DoesNotContain(dto.Items, s => s.Id == stay);
    }
}
