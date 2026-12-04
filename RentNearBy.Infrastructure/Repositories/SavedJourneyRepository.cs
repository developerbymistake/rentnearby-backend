using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Repositories;

public class SavedJourneyRepository(ApplicationDbContext context) : ISavedJourneyRepository
{
    private sealed record LegMatchRow(Guid TaxiId, Guid RouteId, int Fare);

    public async Task<SavedJourney?> GetOwnedAsync(Guid id, Guid userId, bool tracked)
    {
        var query = context.Set<SavedJourney>().Include(j => j.Legs).Where(j => j.Id == id && j.UserId == userId && !j.IsDeleted);
        if (!tracked) query = query.AsNoTracking();
        return await query.FirstOrDefaultAsync();
    }

    public async Task<JourneyLegMatch?> FindOnLegAsync(Guid taxiId, double fromLat, double fromLng, double toLat, double toLng)
    {
        var radius = TaxiLimits.MatchRadiusMeters;
        var direct = await context.Database.SqlQuery<LegMatchRow>($"""
            WITH q AS (
                SELECT ST_MakePoint({fromLng}::float8, {fromLat}::float8)::geography AS f,
                       ST_MakePoint({toLng}::float8, {toLat}::float8)::geography     AS t
            )
            SELECT r."TaxiListingId" AS "TaxiId", r."Id" AS "RouteId", r."Fare"
            FROM "TaxiRoutes" r CROSS JOIN q
            JOIN "TaxiListings" t ON t."Id" = r."TaxiListingId"
              AND t."Status" = 'Approved' AND t."IsAvailable" = TRUE AND t."IsDeleted" = FALSE
            WHERE r."TaxiListingId" = {taxiId} AND NOT r."HiddenByPlan"
              AND ((ST_DWithin(r."FromPoint", q.f, {radius}::float8) AND ST_DWithin(r."ToPoint", q.t, {radius}::float8))
                OR (ST_DWithin(r."FromPoint", q.t, {radius}::float8) AND ST_DWithin(r."ToPoint", q.f, {radius}::float8)))
            ORDER BY r."Fare"
            LIMIT 1
            """).ToListAsync();
        return direct.Count > 0 ? new JourneyLegMatch(direct[0].TaxiId, direct[0].RouteId, direct[0].Fare) : null;
    }

    public async Task UnlinkTripAsync(Guid tripId)
        => await context.Set<SavedJourney>()
            .Where(j => j.TripId == tripId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.TripId, (Guid?)null));
}
