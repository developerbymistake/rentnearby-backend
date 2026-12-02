using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;

namespace RentNearBy.Tests.Owner.Journeys;

// JT-B-CNT-1..3 and the FB-W1 / FB-W2 SQL cases on a real PostgreSQL (RENTNEARBY_TEST_DB). WRITTEN, NOT RUN here
// (no PostGIS on the build machine). Rows are inserted by hand; the counting runs through the real call sites
// (Complete handler, TripRepository.TryCompleteAsync) or the counter statements inside a transaction.
public class CompletedCountersJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static DateOnly Today => TripExecutionRules.TodayIst(DateTime.UtcNow);

    private static async Task<Guid> PlannedTripAsync(JourneyHarness h, Guid seeker, DateOnly? endDate)
    {
        var id = await h.AddPlanAsync(seeker, 2);
        await using var s = h.NewScope();
        await s.Db.Trips.Where(t => t.Id == id).ExecuteUpdateAsync(u => u
            .SetProperty(t => t.State, RentNearBy.Core.Models.Outings.OutingStates.Active)
            .SetProperty(t => t.StartDate, endDate.HasValue ? endDate.Value.AddDays(-1) : null)
            .SetProperty(t => t.EndDate, endDate));
        return id;
    }

    private static async Task<Guid> EnquiryAsync(JourneyHarness h, Guid tripId, Guid traveller, Guid host, Guid listing,
        string status, DateOnly checkOut, string kind = TripEnquiryKinds.Stay)
    {
        var id = Guid.NewGuid();
        await using var s = h.NewScope();
        s.Db.TripEnquiries.Add(new TripEnquiry
        {
            Id = id, TripId = tripId, TravellerUserId = traveller, OwnerUserId = host, Kind = kind, ListingId = listing,
            ListingName = "Lake View Stay", CheckIn = checkOut.AddDays(-1), CheckOut = checkOut, Status = status,
            ExpiresAt = DateTime.UtcNow.AddDays(1), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await s.Db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> BookingAsync(JourneyHarness h, Guid tripId, Guid traveller, Guid driver, Guid listing,
        string status, bool started)
    {
        var id = Guid.NewGuid();
        await using var s = h.NewScope();
        s.Db.Set<TaxiBooking>().Add(new TaxiBooking
        {
            Id = id, RequestId = Guid.NewGuid(), OfferId = Guid.NewGuid(), TripId = tripId, DriverListingId = listing,
            DriverUserId = driver, TravellerUserId = traveller, Status = status, DriverName = "Ravi", TravellerName = "Asha",
            TripName = "Trip", PickupCityName = "Nainital", VehicleName = "Dzire", Seats = 4,
            DateFrom = Today.AddDays(-3), DateTo = Today.AddDays(-1), BookedAt = DateTime.UtcNow.AddDays(-5),
            StartedAt = started ? DateTime.UtcNow.AddDays(-3) : null,
        });
        await s.Db.SaveChangesAsync();
        return id;
    }

    private async Task<(int Trips, int Bookings)> CountersAsync(Guid userId)
    {
        await using var read = CreateContext();
        var u = await read.Users.AsNoTracking().Where(x => x.Id == userId)
            .Select(x => new { x.CompletedTripsCount, x.CompletedBookingsCount }).FirstAsync();
        return (u.CompletedTripsCount, u.CompletedBookingsCount);
    }

    private async Task CountTaxiAsync(Guid bookingId)
    {
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await TripCompletionCounter.CountTaxiBookingInTxAsync(ctx, bookingId);
        await tx.CommitAsync();
    }

    private async Task CleanupBookingsAsync(params Guid[] bookingIds)
    {
        await using var c = CreateContext();
        await c.Set<TaxiBooking>().Where(b => bookingIds.Contains(b.Id)).ExecuteDeleteAsync();
    }

    // ---------- JT-B-CNT-1: Seeker ----------

    // ---------- Spec C: level-up congratulation (travel levels) ----------

    private async Task SetTripsAsync(Guid userId, int count)
    {
        await using var c = CreateContext();
        await c.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"CompletedTripsCount\" = {count} WHERE \"Id\" = {userId}");
    }

    // ---------- JT-B-CNT-2: Stay Owner ----------

    // ---------- JT-B-CNT-3: Taxi Driver ----------

    [IntegrationFact]
    public async Task Driver_counts_a_started_ride_once_and_never_an_unstarted_or_cancelled_one()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var driver = await h.AddTaxiDriverAsync();
        var taxi = await h.AddTaxiAsync(driver);
        var trip = await PlannedTripAsync(h, seeker, Today.AddDays(1));

        var ridden = await BookingAsync(h, trip, seeker, driver, taxi, BookingStates.Completed, started: true);
        await Task.WhenAll(CountTaxiAsync(ridden), CountTaxiAsync(ridden));
        await CountTaxiAsync(ridden);
        Assert.Equal((0, 1), await CountersAsync(driver));

        var autoFromBooked = await BookingAsync(h, trip, seeker, driver, taxi, BookingStates.Completed, started: false);
        var cancelled = await BookingAsync(h, trip, seeker, driver, taxi, BookingStates.Cancelled, started: true);
        await CountTaxiAsync(autoFromBooked);
        await CountTaxiAsync(cancelled);
        Assert.Equal((0, 1), await CountersAsync(driver));

        await using (var s = h.NewScope())
            await s.Db.TaxiListings.Where(l => l.Id == taxi).ExecuteUpdateAsync(u => u.SetProperty(l => l.IsDeleted, true));
        Assert.Equal((0, 1), await CountersAsync(driver));
        await CleanupBookingsAsync(ridden, autoFromBooked, cancelled);
    }
}
