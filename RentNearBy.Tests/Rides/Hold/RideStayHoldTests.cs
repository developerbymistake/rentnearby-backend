using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Rides.Hold;

// A ride with a booked stay night completes one day later; EndsAt (lists, join, edit) never moves; plans and events unchanged.
public class RideStayHoldTests
{
    [Fact]
    public void The_sweep_holds_only_a_ride_with_a_booked_stay_for_one_day()
    {
        var hold = OutingCompletionSweep.NotHeldSql;
        Assert.Contains("x.\"Kind\" <> 'R'", hold);
        Assert.Contains("x.\"EndsAt\" <= now() - interval '1 days'", hold);
        Assert.Contains("e.\"TripId\" = x.\"Id\" AND e.\"Kind\" = 'Stay' AND e.\"Status\" IN ('ConfirmedByBoth', 'BookedByTraveller')", hold);
        Assert.Equal(1, OutingLimits.RideStayNights);
        Assert.Contains($"x.\"EndsAt\" <= now() AND {hold}", OutingCompletionSweep.BatchSql);
        Assert.DoesNotContain("{", OutingCompletionSweep.BatchSql);
    }

    [Fact]
    public void The_hold_names_exactly_the_booked_stay_statuses()
    {
        Assert.Equal([TripEnquiryStatuses.ConfirmedByBoth, TripEnquiryStatuses.BookedByTraveller], TripEnquiryStatuses.Booked);
        Assert.Equal("Stay", TripEnquiryKinds.Stay);
    }

    // A held ride's Waiting join requests still close when its day ends.
    [Fact]
    public void Waiting_requests_of_a_held_ride_close_at_ends_at()
    {
        var held = OutingCompletionSweep.HeldRidesSql;
        Assert.Contains("x.\"Kind\" = 'R'", held);
        Assert.Contains("x.\"EndsAt\" <= now() AND x.\"EndsAt\" > now() - interval '1 days'", held);
        Assert.Contains($"r.\"TripId\" IN (SELECT \"Id\" FROM done UNION ALL {held})", OutingCompletionSweep.BatchSql);
    }

    [Fact]
    public void A_held_ride_reads_live_and_a_completed_one_completed()
    {
        var day = new DateOnly(2027, 1, 10);
        Assert.Equal(OutingWireStatuses.Live, OutingWireStatuses.Of(OutingStates.Active, OutingKinds.Ride, null, day, day, day.AddDays(1)));
        Assert.Equal(OutingWireStatuses.Completed,
            OutingWireStatuses.Of(OutingStates.Completed, OutingKinds.Ride, null, day, day, day.AddDays(1)));
    }
}

// The hold on a real PostgreSQL (RENTNEARBY_TEST_DB; NOT RUN on the build PC).
public class RideStayHoldIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static async Task<Guid> RideAsync(ApplicationDbContext ctx, Guid owner, TimeSpan endedAgo)
    {
        var start = DateTime.UtcNow.AddDays(-2);
        var day = OutingClock.EventDate(start);
        var trip = TripBuilder.Event(owner, DateTime.UtcNow).With(t =>
        {
            t.Kind = OutingKinds.Ride;
            t.EventAt = start;
            t.StartDate = day;
            t.EndDate = day;
            t.PlaceName = null;
            t.PlaceDetail = null;
            t.PlaceRef = null;
            t.PlaceLatitude = null;
            t.PlaceLongitude = null;
            t.MeetName = "Tallital Boat Club";
            t.MeetLandmark = "In front of the gate";
            t.MeetLatitude = 29.38;
            t.MeetLongitude = 79.46;
        }).Build();
        ctx.Trips.Add(trip);
        await ctx.SaveChangesAsync();
        await ctx.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "Trips" SET "EndsAt" = now() - {endedAgo} WHERE "Id" = {trip.Id}""");
        return trip.Id;
    }

    private static async Task StayAsync(ApplicationDbContext ctx, Guid trip, Guid traveller, string status)
    {
        ctx.TripEnquiries.Add(new TripEnquiry
        {
            Id = Guid.NewGuid(), TripId = trip, TravellerUserId = traveller, Kind = TripEnquiryKinds.Stay, ListingId = Guid.NewGuid(),
            ListingName = "Lake view stay", Status = status, CheckIn = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2)),
            CheckOut = DateOnly.FromDateTime(DateTime.UtcNow), ExpiresAt = DateTime.UtcNow.AddDays(1),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private static Task<string> StateAsync(ApplicationDbContext ctx, Guid id)
        => ctx.Trips.Where(t => t.Id == id).Select(t => t.State).SingleAsync();

    [IntegrationFact]
    public async Task A_ride_with_a_booked_stay_completes_one_day_after_its_end_and_others_at_once()
    {
        await using var ctx = CreateContext();
        var people = await BuddySeed.UsersAsync(ctx, 2);
        foreach (var id in people) await SocialSeed.ProfileAsync(ctx, id, SocialGenders.Male); // batch-loop: test seed
        var owner = people[0];
        var held = await RideAsync(ctx, owner, TimeSpan.FromHours(2));
        await StayAsync(ctx, held, owner, TripEnquiryStatuses.ConfirmedByBoth);
        var request = await OutingSeed.JoinRequestAsync(ctx, held, owner, people[1]);
        var heldOver = await RideAsync(ctx, owner, TimeSpan.FromHours(25));
        await StayAsync(ctx, heldOver, owner, TripEnquiryStatuses.BookedByTraveller);
        var asked = await RideAsync(ctx, owner, TimeSpan.FromHours(2));
        await StayAsync(ctx, asked, owner, TripEnquiryStatuses.Asked);
        var plain = await RideAsync(ctx, owner, TimeSpan.FromHours(2));
        var plan = await OutingSeed.PlanAsync(ctx, owner);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "EndsAt" = now() - interval '1 minute' WHERE "Id" = {plan}""");

        var done = await OutingCompletionSweep.RunBatchAsync(ctx, CancellationToken.None);

        Assert.DoesNotContain(held, done);
        Assert.Equal(OutingStates.Active, await StateAsync(ctx, held));
        Assert.Equal(JoinRequestStatuses.Closed, await ctx.Set<TripJoinRequest>().Where(r => r.Id == request).Select(r => r.Status).SingleAsync());
        Assert.Contains(heldOver, done);
        Assert.Contains(asked, done);
        Assert.Contains(plain, done);
        Assert.Contains(plan, done);
    }
}
