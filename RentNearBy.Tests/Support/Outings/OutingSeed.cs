using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Tests.Support.Outings;

// Seed rows for integration tests (plain context, real clock so "EndsAt > now()" holds in SQL). Fresh ids every call.
public static class OutingSeed
{
    public static async Task<Guid> PlanAsync(ApplicationDbContext db, Guid owner, string visibility = OutingVisibilities.Public,
        string joinGender = "A", short seats = 6, int startInDays = 10, int nights = 2, string title = "Nainital with friends")
    {
        var now = DateTime.UtcNow;
        var start = IstTime.TodayIst(now).AddDays(startInDays);
        var end = start.AddDays(nights);
        var trip = TripBuilder.Plan(owner, now).Titled(title).Visible(visibility).For(joinGender).WithSeats(seats)
            .With(t =>
            {
                t.StartDate = start;
                t.EndDate = end;
                t.EndsAt = OutingClock.EndsAtExact(end);
            })
            .Build();
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return trip.Id;
    }

    public static async Task<Guid> RoughPlanAsync(ApplicationDbContext db, Guid owner, string visibility = OutingVisibilities.Public,
        int months = OutingLimits.WindowMonthsDefault, short seats = 6)
    {
        var trip = TripBuilder.RoughPlan(owner, months, DateTime.UtcNow).Visible(visibility).WithSeats(seats).Build();
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return trip.Id;
    }

    public static async Task<Guid> EventAsync(ApplicationDbContext db, Guid owner, string visibility = OutingVisibilities.Public,
        string joinGender = "A", short seats = 6)
    {
        var trip = TripBuilder.Event(owner, DateTime.UtcNow).Visible(visibility).For(joinGender).WithSeats(seats).Build();
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return trip.Id;
    }

    public static async Task<List<Guid>> PlacesAsync(ApplicationDbContext db, Guid trip, int count)
    {
        var ids = new List<Guid>();
        for (var i = 1; i <= count; i++)
        {
            var place = OutingRows.Place(trip, i);
            db.TripPlaces.Add(place);
            ids.Add(place.Id);
        }
        await db.SaveChangesAsync();
        return ids;
    }

    public static async Task<Guid> JoinRequestAsync(ApplicationDbContext db, Guid trip, Guid owner, Guid requester, bool viaLink = false)
    {
        var row = OutingRows.JoinRequest(trip, owner, requester, viaLink: viaLink);
        row.CreatedAt = DateTime.UtcNow;
        db.Set<RentNearBy.Core.Entities.Social.TripJoinRequest>().Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    // Seeds write member rows directly, so the stored counter is set from them (services use IOutingSeats).
    public static Task SyncMemberCountAsync(ApplicationDbContext db, Guid trip)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "Trips" t SET "MemberCount" = (
                SELECT count(*) FROM "TripMembers" m WHERE m."TripId" = t."Id" AND m."Status" = {TripMemberStatuses.Joined})
            WHERE t."Id" = {trip}
            """);

    public static async Task<int> JoinedCountAsync(ApplicationDbContext db, Guid trip)
        => await db.Set<TripMember>().CountAsync(m => m.TripId == trip && m.Status == TripMemberStatuses.Joined);
}
