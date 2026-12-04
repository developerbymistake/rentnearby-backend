using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Tests.Data;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration.Journeys;

// T1: a solo traveller asks one stay, the host offers, the traveller accepts; the other rows are his own marks.
public class T1SoloStayAskJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Traveller_cancel_reason_is_stored_trimmed_once_and_returned()
    {
        await using var h = new JourneyHarness(Db);
        var traveller = await h.AddSeekerAsync();
        var host = await h.AddStayOwnerAsync();
        var stay = await h.AddStayAsync(host);
        var tripId = await h.AddPlanAsync(traveller);
        var id = Guid.NewGuid();
        await using (var s = h.NewScope())
        {
            s.Db.TripEnquiries.Add(new RentNearBy.Core.Entities.TripEnquiry
            {
                Id = id, TripId = tripId, TravellerUserId = traveller, OwnerUserId = host, ListingId = stay,
                ListingName = "Lake View Stay", Status = RentNearBy.Core.Models.TripEnquiryStatuses.ConfirmedByBoth, Day = 1,
                CheckIn = h.Start, CheckOut = h.Start.AddDays(1), ExpiresAt = DateTime.UtcNow.AddDays(1),
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await s.Db.SaveChangesAsync();
        }

        var first = await h.CancelAsync(id, traveller, "  Plans changed  ");
        var again = await h.CancelAsync(id, traveller, "Another reason");

        Assert.Equal(200, StatusOf(first));
        Assert.Equal("Plans changed", DataOf<TripEnquiryDto>(first).CancelReason);
        Assert.Equal("Plans changed", DataOf<TripEnquiryDto>(again).CancelReason);
        var push = Assert.Single(h.Notifier.Events, n => n.TargetUserId == host);
        Assert.DoesNotContain("Plans changed", push.Body);
    }
}
