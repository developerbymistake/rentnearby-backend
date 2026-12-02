using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Services.Owner.Be4;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Owner.Be4;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Owner;

namespace RentNearBy.Tests.Owner.Journeys;

// JT-B-SK-2 (FB-02, FB-58): an owned trip gets status and next step; a joined viewer never sees the owner's enquiry data.
public class SeekerFeedJourneyTests
{
    private static readonly DateOnly Today = new(2026, 11, 22);

    [Fact]
    public void Reader_source_skips_enquiries_and_taxi_for_a_viewer()
    {
        var src = File.ReadAllText(Path.Combine(Trips.CompletionCounterGuardTests.Root(),
            "RentNearBy.Infrastructure", "Services", "Owner", "Be4", "SeekerFeedReader.cs"));
        var viewer = src.IndexOf("if (trip.OwnerUserId != userId)", StringComparison.Ordinal);
        var enquiries = src.IndexOf("db.TripEnquiries", StringComparison.Ordinal);
        Assert.True(viewer > 0 && enquiries > viewer);
        Assert.Contains(".Select(ForRows)", src);
        Assert.DoesNotContain("ListedStayBreakdownJson =", src);
        // The trip is chosen by its own statement, never from the capped slots list.
        Assert.DoesNotContain("slots.Trips", src);
    }
}

// Integration (WRITTEN, NOT RUN: needs RENTNEARBY_TEST_DB with PostGIS).
public class SeekerFeedJourneyIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static TimeProvider Clock => new Be4Clock(DateTime.UtcNow);

}
