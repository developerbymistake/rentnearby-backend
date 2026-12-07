using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services;

// The only writer of Users.CompletedTripsCount and Users.CompletedBookingsCount (owner feature, D-03..D-06, D-36).
// Each method is ONE statement: a data-modifying CTE claims the once-per-row guard (CompletionCountedAt IS NULL) and the
// outer UPDATE adds to the counter only for the rows it claimed. No read-modify-write, so a retry or a parallel call
// claims nothing and adds nothing. Every value is bound. Callers run it inside the completing transaction, after the
// Completed status write; the counter rolls back with it.
//
// Lock order: Trip row (held by both trip callers) -> TripEnquiries rows -> Users rows, Users last. Taxi: request lock
// (held) -> booking -> listing (RidesCompleted) -> Users. The Users update touches no key column, so it never waits on
// the KEY SHARE locks of the owner calendar writers. A rare deadlock with an account deletion is resolved by the
// deletion's single retry.
//
// Spec C: only the seeker statement (TripSql) returns the new count; when it reaches a travel level, LevelUpNotice writes the
// congratulation in the same transaction. The two host/driver counters (CompletedBookingsCount) never send one.
//
// Nothing else changes the counters: trip delete, retention clean-up, role change, leaving a trip and the deletion of
// another account keep them (guarded by CompletionCounterGuardTests).
public static class TripCompletionCounter
{
    // Seeker counter (D-03, D-04). Returns the counted owner with the new count (no row = not counted now).
    internal const string TripSql = """
        WITH c AS (
          UPDATE "Trips" t SET "CompletionCountedAt" = now()
          WHERE t."Id" = @trip AND t."State" = @completed
            AND t."CompletionCountedAt" IS NULL
            AND t."EndDate" IS NOT NULL AND t."EndDate" < @today
            AND ( EXISTS (SELECT 1 FROM "TripEnquiries" e WHERE e."TripId" = t."Id" AND e."Status" = @confirmed)
               OR EXISTS (SELECT 1 FROM "TaxiBookings" b WHERE b."TripId" = t."Id" AND b."TravellerUserId" = t."OwnerUserId"
                          AND b."Status" IN (@booked, @inProgress, @bookingCompleted)) )
          RETURNING t."OwnerUserId"),
        n AS (
          UPDATE "Users" u SET "CompletedTripsCount" = u."CompletedTripsCount" + 1
          FROM c WHERE u."Id" = c."OwnerUserId"
          RETURNING u."Id", u."CompletedTripsCount", u."Name", u."IsActive", u."RoleId")
        SELECT n."Id" AS "UserId", n."CompletedTripsCount" AS "NewCount", n."Name", n."IsActive", n."RoleId" FROM n
        """;

    // Stay Owner counter, plus a driver's confirmed taxi lead (D-05): one statement for every host of the trip.
    // A ride with a booked stay completes by the sweep only after its check-out day (OutingCompletionSweep.NotHeldSql), so
    // the strict rule holds there too; the owner may complete it on the check-out day itself, after which no stay action
    // or later pass exists, so a ride stay also counts on its check-out day (<=). Plan and event stays end on or before
    // EndDate (<). Once per row (CompletionCountedAt), whichever completion comes first.
    internal const string HostsSql = """
        WITH c AS (
          UPDATE "TripEnquiries" e SET "CompletionCountedAt" = now()
          WHERE e."TripId" = @trip AND e."Status" = @confirmed AND e."CompletionCountedAt" IS NULL
            AND e."CheckOut" IS NOT NULL
            AND EXISTS (SELECT 1 FROM "Trips" t WHERE t."Id" = e."TripId" AND t."State" = @completed
                        AND (e."CheckOut" < @today OR (t."Kind" = @ride AND e."CheckOut" <= @today)))
          RETURNING e."OwnerUserId"),
        g AS (SELECT "OwnerUserId", count(*)::int AS n FROM c WHERE "OwnerUserId" IS NOT NULL GROUP BY "OwnerUserId")
        UPDATE "Users" u SET "CompletedBookingsCount" = u."CompletedBookingsCount" + g.n
        FROM g WHERE u."Id" = g."OwnerUserId"
        """;

    // Taxi Driver counter (D-06): a Completed booking whose ride was started in the app.
    internal const string TaxiBookingSql = """
        WITH c AS (
          UPDATE "TaxiBookings" b SET "CompletionCountedAt" = now()
          WHERE b."Id" = @booking AND b."Status" = @bookingCompleted AND b."CompletionCountedAt" IS NULL
            AND b."StartedAt" IS NOT NULL
          RETURNING b."DriverUserId")
        UPDATE "Users" u SET "CompletedBookingsCount" = u."CompletedBookingsCount" + 1
        FROM c WHERE u."Id" = c."DriverUserId"
        """;

    // The completion sweep: TripSql and HostsSql over a batch of trips (= ANY(@trips)), two statements per batch.
    internal const string TripsBatchSql = """
        WITH c AS (
          UPDATE "Trips" t SET "CompletionCountedAt" = now()
          WHERE t."Id" = ANY(@trips) AND t."State" = @completed
            AND t."CompletionCountedAt" IS NULL
            AND t."EndDate" IS NOT NULL AND t."EndDate" < @today
            AND ( EXISTS (SELECT 1 FROM "TripEnquiries" e WHERE e."TripId" = t."Id" AND e."Status" = @confirmed)
               OR EXISTS (SELECT 1 FROM "TaxiBookings" b WHERE b."TripId" = t."Id" AND b."TravellerUserId" = t."OwnerUserId"
                          AND b."Status" IN (@booked, @inProgress, @bookingCompleted)) )
          RETURNING t."OwnerUserId"),
        g AS (SELECT "OwnerUserId", count(*)::int AS n FROM c WHERE "OwnerUserId" IS NOT NULL GROUP BY "OwnerUserId"),
        u AS (
          UPDATE "Users" u SET "CompletedTripsCount" = u."CompletedTripsCount" + g.n
          FROM g WHERE u."Id" = g."OwnerUserId"
          RETURNING u."Id", u."CompletedTripsCount", g.n, u."Name", u."IsActive", u."RoleId")
        SELECT u."Id" AS "UserId", u."CompletedTripsCount" AS "NewCount", u.n AS "Added", u."Name", u."IsActive", u."RoleId" FROM u
        """;

    internal const string HostsBatchSql = """
        WITH c AS (
          UPDATE "TripEnquiries" e SET "CompletionCountedAt" = now()
          WHERE e."TripId" = ANY(@trips) AND e."Status" = @confirmed AND e."CompletionCountedAt" IS NULL
            AND e."CheckOut" IS NOT NULL
            AND EXISTS (SELECT 1 FROM "Trips" t WHERE t."Id" = e."TripId" AND t."State" = @completed
                        AND (e."CheckOut" < @today OR (t."Kind" = @ride AND e."CheckOut" <= @today)))
          RETURNING e."OwnerUserId"),
        g AS (SELECT "OwnerUserId", count(*)::int AS n FROM c WHERE "OwnerUserId" IS NOT NULL GROUP BY "OwnerUserId")
        UPDATE "Users" u SET "CompletedBookingsCount" = u."CompletedBookingsCount" + g.n
        FROM g WHERE u."Id" = g."OwnerUserId"
        """;

    // Level-up notices only for owners whose count crossed a level start (rare): the statement count stays constant otherwise.
    public static async Task CountCompletedTripsInTxAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> tripIds, DateOnly todayIst, CancellationToken ct = default)
    {
        if (tripIds.Count == 0) return;
        var trips = new NpgsqlParameter("trips", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = tripIds.ToArray() };
        var rows = await db.Database.SqlQueryRaw<BatchCountedRow>(TripsBatchSql,
            trips, Date("today", todayIst), Text("completed", RentNearBy.Core.Models.Outings.OutingStates.Completed),
            Text("confirmed", TripEnquiryStatuses.ConfirmedByBoth), Text("booked", BookingStates.Booked),
            Text("inProgress", BookingStates.InProgress), Text("bookingCompleted", BookingStates.Completed)).ToListAsync(ct);
        foreach (var r in rows)
            for (var count = r.NewCount - r.Added + 1; count <= r.NewCount; count++)
                if (LevelUpNotice.CopyFor(r.UserId, count, r.Name, r.IsActive && r.RoleId == UserRoles.SeekerId) is { } copy)
                    await LevelUpNotice.WriteInTxAsync(db, r.UserId, copy, ct);
        await db.Database.ExecuteSqlRawAsync(HostsBatchSql,
            [
                new NpgsqlParameter("trips", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = tripIds.ToArray() },
                Date("today", todayIst), Text("completed", RentNearBy.Core.Models.Outings.OutingStates.Completed),
                Text("confirmed", TripEnquiryStatuses.ConfirmedByBoth), Text("ride", RentNearBy.Core.Models.Outings.OutingKinds.Ride),
            ], ct);
    }

    private sealed class BatchCountedRow
    {
        public Guid UserId { get; set; }
        public int NewCount { get; set; }
        public int Added { get; set; }
        public string? Name { get; set; }
        public bool IsActive { get; set; }
        public Guid RoleId { get; set; }
    }

    // Both trip statements, in the documented lock order. Called right after the trip's Completed write.
    public static async Task CountCompletedTripInTxAsync(ApplicationDbContext db, Guid tripId, DateOnly todayIst, CancellationToken ct = default)
    {
        await CountTripInTxAsync(db, tripId, todayIst, ct);
        await CountHostsInTxAsync(db, tripId, todayIst, ct);
    }

    // Returns 1 when the trip was counted now, else 0. The +1 returns the new count: when it is the first number of a travel
    // level (spec C), the level-up congratulation (inbox row + push, once per level) is written in the same transaction.
    public static async Task<int> CountTripInTxAsync(ApplicationDbContext db, Guid tripId, DateOnly todayIst, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<CountedRow>(TripSql,
            Uuid("trip", tripId), Date("today", todayIst), Text("completed", RentNearBy.Core.Models.Outings.OutingStates.Completed),
            Text("confirmed", TripEnquiryStatuses.ConfirmedByBoth), Text("booked", BookingStates.Booked),
            Text("inProgress", BookingStates.InProgress), Text("bookingCompleted", BookingStates.Completed)).ToListAsync(ct);
        // One trip has one owner: at most one row.
        if (rows.FirstOrDefault() is { } r
            && LevelUpNotice.CopyFor(r.UserId, r.NewCount, r.Name, r.IsActive && r.RoleId == UserRoles.SeekerId) is { } copy)
            await LevelUpNotice.WriteInTxAsync(db, r.UserId, copy, ct);
        return rows.Count;
    }

    private sealed class CountedRow
    {
        public Guid UserId { get; set; }
        public int NewCount { get; set; }
        public string? Name { get; set; }
        public bool IsActive { get; set; }
        public Guid RoleId { get; set; }
    }

    public static Task<int> CountHostsInTxAsync(ApplicationDbContext db, Guid tripId, DateOnly todayIst, CancellationToken ct = default)
        => db.Database.ExecuteSqlRawAsync(HostsSql,
            [
                Uuid("trip", tripId), Date("today", todayIst), Text("completed", RentNearBy.Core.Models.Outings.OutingStates.Completed),
                Text("confirmed", TripEnquiryStatuses.ConfirmedByBoth), Text("ride", RentNearBy.Core.Models.Outings.OutingKinds.Ride),
            ], ct);

    public static Task<int> CountTaxiBookingInTxAsync(ApplicationDbContext db, Guid bookingId, CancellationToken ct = default)
        => db.Database.ExecuteSqlRawAsync(TaxiBookingSql,
            [Uuid("booking", bookingId), Text("bookingCompleted", BookingStates.Completed)], ct);

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };
    private static NpgsqlParameter Date(string name, DateOnly value) => new(name, NpgsqlDbType.Date) { Value = value };
    private static NpgsqlParameter Text(string name, string value) => new(name, NpgsqlDbType.Text) { Value = value };
}
