using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// IOutingPlacesReader: one indexed read on ix_tripplaces_trip_order. No access check: the caller already holds its role.
public sealed class OutingPlacesReader(ApplicationDbContext db) : IOutingPlacesReader
{
    public async Task<OutingPlaces> ReadAsync(Guid tripId, CancellationToken ct = default)
    {
        var rows = await db.TripPlaces.AsNoTracking()
            .Where(p => p.TripId == tripId)
            .OrderBy(p => p.Position).ThenBy(p => p.Id)
            .Select(p => new OutingPlace(p.SpotId, p.Name, p.Category, p.Latitude, p.Longitude, p.ImageUrl, p.DayNumber))
            .ToListAsync(ct);
        return rows.Count == 0 ? OutingPlaces.Empty : new OutingPlaces(rows, rows.Any(p => p.Day != null));
    }
}
