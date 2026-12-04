using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Infrastructure.Repositories;

public class TripRepository(ApplicationDbContext context) : Repository<Trip>(context), ITripRepository
{
    public async Task<Trip?> GetByIdForOwnerAsync(Guid id, Guid ownerUserId)
        => await _dbSet.FirstOrDefaultAsync(t => t.Id == id && t.OwnerUserId == ownerUserId && t.State != OutingStates.Deleted);

    public async Task<(IReadOnlyList<Trip> Items, Guid? Next)> GetDateReminderCandidatesAsync(
        DateOnly[] startsIn, DateOnly[] startsToday, Guid? after, int take)
    {
        var size = Math.Max(1, take);
        if (startsIn.Length + startsToday.Length == 0) return (Array.Empty<Trip>(), null);
        var active = OutingStates.Active;
        var exact = OutingDateModes.Exact;
        var plan = OutingKinds.Plan;
        var eventKind = OutingKinds.Event;
        // Mute is the owner's setting only (TripTimerService): the members of a muted plan are still reminded. A plan is picked
        // while somebody is left to tell: the unmuted owner (d3/d0 key) or its Joined members (d3m/d0m key). A muted plan
        // without members is never picked.
        var joined = TripMemberStatuses.Joined;
        var ids = await _context.Database
            .SqlQuery<Guid>($"""
                SELECT t."Id" AS "Value" FROM "Trips" t
                WHERE t."State" = {active} AND ((t."Kind" = {plan} AND t."DateMode" = {exact}) OR t."Kind" = {eventKind})
                  AND t."LockedAt" IS NULL AND t."HiddenByAdminAt" IS NULL
                  AND ({after}::uuid IS NULL OR t."Id" > {after}::uuid)
                  AND ((t."StartDate" = ANY({startsIn}) AND (
                          (t."MutedAt" IS NULL AND NOT EXISTS (SELECT 1 FROM "TripPushLogs" p
                              WHERE p."DedupeKey" = 'd3:' || t."Id"::text || ':' || to_char(t."StartDate", 'YYYYMMDD')))
                          OR (EXISTS (SELECT 1 FROM "TripMembers" m WHERE m."TripId" = t."Id" AND m."Status" = {joined})
                              AND NOT EXISTS (SELECT 1 FROM "TripPushLogs" p
                              WHERE p."DedupeKey" = 'd3m:' || t."Id"::text || ':' || to_char(t."StartDate", 'YYYYMMDD')))))
                    OR (t."StartDate" = ANY({startsToday}) AND (
                          (t."MutedAt" IS NULL AND NOT EXISTS (SELECT 1 FROM "TripPushLogs" p
                              WHERE p."DedupeKey" = 'd0:' || t."Id"::text || ':' || to_char(t."StartDate", 'YYYYMMDD')))
                          OR (EXISTS (SELECT 1 FROM "TripMembers" m WHERE m."TripId" = t."Id" AND m."Status" = {joined})
                              AND NOT EXISTS (SELECT 1 FROM "TripPushLogs" p
                              WHERE p."DedupeKey" = 'd0m:' || t."Id"::text || ':' || to_char(t."StartDate", 'YYYYMMDD'))))))
                ORDER BY t."Id"
                LIMIT {size}
                """)
            .ToListAsync();
        if (ids.Count == 0) return (Array.Empty<Trip>(), null);
        var trips = await _dbSet.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync();
        var order = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        return (trips.OrderBy(t => order[t.Id]).ToList(), ids.Count == size ? (Guid?)ids[^1] : null);
    }

    public Task<List<Trip>> GetByIdsForOwnerAsync(IReadOnlyCollection<Guid> ids, Guid ownerUserId)
        => ids.Count == 0
            ? Task.FromResult(new List<Trip>())
            : _dbSet.AsNoTracking().Where(t => ids.Contains(t.Id) && t.OwnerUserId == ownerUserId && t.State != OutingStates.Deleted).ToListAsync();
}

// The trip's taxi request and bookings of the new tables (contract section 4). The traveller of a request is the trip
// owner, so every read goes through the traveller indexes (ix_taxirequests_traveller, ix_taxibookings_traveller).
public static class TripTaxiRequestReads
{
    // Per trip: the active request, else the latest one; with its offer facts, its newest booking and whether it was rated.
    public static readonly string SummarySql = $"""
        SELECT r."Id" AS "RequestId", r."TripId", r."TravellerUserId", r."Status", r."EndReason", r."Version", r."QueueWaitStartedAt",
               EXISTS (SELECT 1 FROM "TaxiRequestOffers" o
                       WHERE o."RequestId" = r."Id" AND o."Status" = '{OfferStates.Ringing}') AS "HasRingingOffer",
               EXISTS (SELECT 1 FROM "TaxiRequestOffers" o
                       WHERE o."RequestId" = r."Id" AND o."Status" IN ('{OfferStates.Missed}', '{OfferStates.Declined}')) AS "AnyOfferMissedOrDeclined",
               b."Id" AS "BookingId", b."Status" AS "BookingStatus", b."DateFrom" AS "BookingDateFrom", b."DateTo" AS "BookingDateTo",
               b."DriverName", b."VehicleName", b."Seats", b."PickupCityName",
               (b."Id" IS NOT NULL AND EXISTS (SELECT 1 FROM "TaxiRatings" x WHERE x."BookingId" = b."Id")) AS "Rated"
        FROM (
            SELECT DISTINCT ON (q."TripId") q."Id", q."TripId", q."TravellerUserId", q."Status", q."EndReason", q."Version", q."QueueWaitStartedAt"
            FROM "TaxiRequests" q
            WHERE q."TravellerUserId" = ANY(@owners) AND q."TripId" = ANY(@trips)
            ORDER BY q."TripId", (q."Status" IN ({RequestStates.ActiveSqlList})) DESC, q."CreatedAt" DESC, q."Id" DESC
        ) r
        LEFT JOIN LATERAL (
            SELECT k."Id", k."Status", k."DateFrom", k."DateTo", k."DriverName", k."VehicleName", k."Seats", k."PickupCityName"
            FROM "TaxiBookings" k
            WHERE k."TravellerUserId" = r."TravellerUserId" AND k."RequestId" = r."Id"
            ORDER BY k."BookedAt" DESC, k."Id" DESC
            LIMIT 1
        ) b ON true
        """;

    public static async Task<TripTaxiRequestSummary?> ReadAsync(ApplicationDbContext db, Trip trip, CancellationToken ct = default)
        => (await ReadManyAsync(db, [trip], ct)).GetValueOrDefault(trip.Id);

    public static async Task<TripTaxiRequestSummary?> ReadAsync(ApplicationDbContext db, Guid tripId, Guid ownerUserId, CancellationToken ct = default)
        => (await ReadByOwnerAsync(db, new Dictionary<Guid, Guid> { [tripId] = ownerUserId }, ct)).GetValueOrDefault(tripId);

    public static Task<Dictionary<Guid, TripTaxiRequestSummary>> ReadManyAsync(
        ApplicationDbContext db, IReadOnlyCollection<Trip> trips, CancellationToken ct = default)
        => ReadByOwnerAsync(db, trips.Where(t => t.OwnerUserId != null).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First().OwnerUserId!.Value), ct);

    private static async Task<Dictionary<Guid, TripTaxiRequestSummary>> ReadByOwnerAsync(
        ApplicationDbContext db, Dictionary<Guid, Guid> owners, CancellationToken ct)
    {
        if (owners.Count == 0) return new Dictionary<Guid, TripTaxiRequestSummary>();
        var rows = await db.Database
            .SqlQueryRaw<SummaryRow>(SummarySql,
                new NpgsqlParameter("owners", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = owners.Values.Distinct().ToArray() },
                new NpgsqlParameter("trips", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = owners.Keys.ToArray() })
            .ToListAsync(ct);
        return Pick(rows, owners);
    }

    // A row counts only for the trip's own owner (one query serves trips of several owners).
    public static Dictionary<Guid, TripTaxiRequestSummary> Pick(IEnumerable<SummaryRow> rows, IReadOnlyDictionary<Guid, Guid> ownerByTrip)
        => rows
            .Where(r => ownerByTrip.TryGetValue(r.TripId, out var owner) && owner == r.TravellerUserId)
            .ToDictionary(r => r.TripId, ToSummary);

    // Booked, in progress and completed taxis of the trip, oldest first (the summary lists them).
    public static async Task<List<TripTaxiBookingSummary>> BookingsAsync(ApplicationDbContext db, Trip trip, CancellationToken ct = default)
        => await db.Set<TaxiBooking>().AsNoTracking()
            .Where(b => b.TravellerUserId == trip.OwnerUserId && b.TripId == trip.Id
                && (b.Status == BookingStates.Booked || b.Status == BookingStates.InProgress || b.Status == BookingStates.Completed))
            .OrderBy(b => b.DateFrom).ThenBy(b => b.BookedAt)
            .Select(b => new TripTaxiBookingSummary(b.Id, b.Status, b.DateFrom, b.DateTo, b.DriverName, b.VehicleName, b.Seats, b.PickupCityName))
            .ToListAsync(ct);

    public static TripTaxiRequestSummary ToSummary(SummaryRow row)
    {
        var waitUntil = row.QueueWaitStartedAt?.AddSeconds(TaxiDispatchRules.QueueWaitSeconds);
        var view = TaxiRequestViewRules.Derive(row.Status, row.EndReason, row.AnyOfferMissedOrDeclined, row.HasRingingOffer, waitUntil, row.Rated);
        var booking = row.BookingId is { } id
            ? new TripTaxiBookingSummary(id, row.BookingStatus ?? string.Empty, row.BookingDateFrom ?? default, row.BookingDateTo ?? default,
                row.DriverName ?? string.Empty, row.VehicleName ?? string.Empty, row.Seats ?? 0, row.PickupCityName ?? string.Empty)
            : null;
        return new TripTaxiRequestSummary(row.RequestId, row.Status, view, row.Version, booking);
    }

    public sealed class SummaryRow
    {
        public Guid RequestId { get; set; }
        public Guid TripId { get; set; }
        public Guid TravellerUserId { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? EndReason { get; set; }
        public long Version { get; set; }
        public DateTime? QueueWaitStartedAt { get; set; }
        public bool HasRingingOffer { get; set; }
        public bool AnyOfferMissedOrDeclined { get; set; }
        public Guid? BookingId { get; set; }
        public string? BookingStatus { get; set; }
        public DateOnly? BookingDateFrom { get; set; }
        public DateOnly? BookingDateTo { get; set; }
        public string? DriverName { get; set; }
        public string? VehicleName { get; set; }
        public short? Seats { get; set; }
        public string? PickupCityName { get; set; }
        public bool Rated { get; set; }
    }
}
