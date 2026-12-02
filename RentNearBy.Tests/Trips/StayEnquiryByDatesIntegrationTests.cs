using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.StayRing;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Trips;

// Stay ask by dates through the real create handler on PostgreSQL (Category=Integration, skipped without one): one row per
// night, an adjacent night joins the Asked row and rings again, a parallel send of one stay keeps one row, and the date refusals.
[Trait("Category", "Integration")]
public class StayEnquiryByDatesIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static CreateTripEnquiryRequest Ask(Guid stay, DateOnly checkIn, int nights = 1)
        => new() { Kind = TripEnquiryKinds.Stay, CheckIn = checkIn, CheckOut = checkIn.AddDays(nights), ListingIds = [stay] };

    private static string? TypeOf(IResult r) => (((IValueHttpResult)r).Value as ApiResponse<object>)?.Error?.Type;

    private async Task<List<TripEnquiry>> OpenRowsAsync(Guid trip)
    {
        await using var read = Db.CreateContext();
        return await read.TripEnquiries.AsNoTracking()
            .Where(e => e.TripId == trip && e.Kind == TripEnquiryKinds.Stay && TripEnquiryStatuses.Open.Contains(e.Status))
            .ToListAsync();
    }

    [IntegrationFact]
    public async Task Night_by_night_to_two_stays_writes_two_rows()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var a = await h.AddStayAsync(await h.AddStayOwnerAsync("Host A"), "Stay A");
        var b = await h.AddStayAsync(await h.AddStayOwnerAsync("Host B"), "Stay B");
        var trip = await h.AddPlanAsync(seeker, 3);

        Assert.Equal(201, StatusOf(await h.AskAsync(trip, seeker, Ask(a, h.Start))));
        Assert.Equal(201, StatusOf(await h.AskAsync(trip, seeker, Ask(b, h.Start.AddDays(1)))));

        var rows = await OpenRowsAsync(trip);
        Assert.Equal(2, rows.Count);
        Assert.Equal((h.Start, h.Start.AddDays(1)), (rows.Single(r => r.ListingId == a).CheckIn!.Value, rows.Single(r => r.ListingId == a).CheckOut!.Value));
        Assert.Equal((h.Start.AddDays(1), h.Start.AddDays(2)), (rows.Single(r => r.ListingId == b).CheckIn!.Value, rows.Single(r => r.ListingId == b).CheckOut!.Value));
    }

    [IntegrationFact]
    public async Task An_adjacent_night_joins_the_asked_row_and_rings_again()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var stay = await h.AddStayAsync(await h.AddStayOwnerAsync());
        var trip = await h.AddPlanAsync(seeker, 3);

        var first = await h.AskAsync(trip, seeker, Ask(stay, h.Start));
        Assert.Equal(201, StatusOf(first));
        var id = Assert.Single(DataOf<TripEnquiryBatchDto>(first).Items).Id;

        var second = await h.AskAsync(trip, seeker, Ask(stay, h.Start.AddDays(1)));
        Assert.Equal(201, StatusOf(second));
        Assert.Equal(id, Assert.Single(DataOf<TripEnquiryBatchDto>(second).Updated));

        var row = Assert.Single(await OpenRowsAsync(trip));
        Assert.Equal(id, row.Id);
        Assert.Equal(TripEnquiryStatuses.Asked, row.Status);
        Assert.Equal((h.Start, h.Start.AddDays(2)), (row.CheckIn!.Value, row.CheckOut!.Value));

        await using var read = Db.CreateContext();
        var reRing = StayRingPushKinds.RingKey(id) + ":";
        Assert.Equal(1, await read.OutboxMessages.AsNoTracking().CountAsync(o => o.Key.StartsWith(reRing)));
    }

    [IntegrationFact]
    public async Task Two_parallel_sends_for_one_stay_keep_one_row_and_the_loser_answers_the_winner()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var stay = await h.AddStayAsync(await h.AddStayOwnerAsync());
        var trip = await h.AddPlanAsync(seeker, 3);

        var results = await Task.WhenAll(
            h.AskAsync(trip, seeker, Ask(stay, h.Start, 2)),
            h.AskAsync(trip, seeker, Ask(stay, h.Start, 2)));

        var row = Assert.Single(await OpenRowsAsync(trip));
        foreach (var result in results)
        {
            Assert.Equal(201, StatusOf(result));
            Assert.Equal(row.Id, Assert.Single(DataOf<TripEnquiryBatchDto>(result).Items).Id);
        }
    }

    [IntegrationFact]
    public async Task An_event_is_refused_with_stay_not_for_events()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var stay = await h.AddStayAsync(await h.AddStayOwnerAsync());
        var trip = await h.AddEventAsync(seeker);

        var result = await h.AskAsync(trip, seeker, Ask(stay, h.Start));
        Assert.Equal((409, SocialErrorTypes.StayNotForEvents), (StatusOf(result), TypeOf(result)));
        Assert.Empty(await OpenRowsAsync(trip));
    }

    [IntegrationFact]
    public async Task Rough_dates_are_refused_with_trip_dates_required()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var stay = await h.AddStayAsync(await h.AddStayOwnerAsync());
        var trip = await h.AddRoughPlanAsync(seeker);

        var result = await h.AskAsync(trip, seeker, Ask(stay, h.Start));
        Assert.Equal((409, SocialErrorTypes.TripDatesRequired), (StatusOf(result), TypeOf(result)));
        Assert.Empty(await OpenRowsAsync(trip));
    }

    [IntegrationFact]
    public async Task A_past_night_is_refused_with_day_in_past()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var stay = await h.AddStayAsync(await h.AddStayOwnerAsync());
        var trip = await h.AddPlanAsync(seeker, days: 4, startInDays: -1);
        var yesterday = IstTime.TodayIst(DateTime.UtcNow).AddDays(-1);

        var result = await h.AskAsync(trip, seeker, Ask(stay, yesterday));
        Assert.Equal((409, SocialErrorTypes.DayInPast), (StatusOf(result), TypeOf(result)));
        Assert.Empty(await OpenRowsAsync(trip));
    }
}
