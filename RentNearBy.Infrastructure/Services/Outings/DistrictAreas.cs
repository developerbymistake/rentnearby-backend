using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

public sealed class DistrictAreas(ApplicationDbContext db) : IDistrictAreas
{
    public async Task<Guid?> ContainingAsync(double latitude, double longitude, CancellationToken ct = default)
    {
        var point = new Point(longitude, latitude) { SRID = 4326 };
        return await db.Districts
            .AsNoTracking()
            .Where(d => d.IsActive && d.Boundary != null && d.Boundary.Contains(point))
            .Select(d => (Guid?)d.Id)
            .FirstOrDefaultAsync(ct);
    }

    public Task<DistrictArea?> FindAsync(Guid districtId, CancellationToken ct = default)
        => db.Districts
            .AsNoTracking()
            .Where(d => d.Id == districtId && d.Boundary != null)
            .Select(d => new DistrictArea(d.Id, d.Name, d.Boundary!))
            .FirstOrDefaultAsync(ct);
}
