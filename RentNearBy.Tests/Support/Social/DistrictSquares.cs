using NetTopologySuite.Geometries;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Tests.Support.Social;

// Square test districts (0.2 degrees wide) at a random point far from India, so the shared database never matches another row.
public static class DistrictSquares
{
    public const double Half = 0.1;

    public static (double Lat, double Lng) FarPoint()
        => (-60 + Random.Shared.NextDouble() * 10, -170 + Random.Shared.NextDouble() * 20);

    public static async Task<Guid> AddAsync(ApplicationDbContext ctx, double lat, double lng, bool active = true)
    {
        var f = new GeometryFactory(new PrecisionModel(), 4326);
        var square = f.CreatePolygon([
            new Coordinate(lng - Half, lat - Half), new Coordinate(lng + Half, lat - Half), new Coordinate(lng + Half, lat + Half),
            new Coordinate(lng - Half, lat + Half), new Coordinate(lng - Half, lat - Half),
        ]);
        var d = new District
        {
            Id = Guid.NewGuid(), Name = "Square " + Random.Shared.Next(), StateName = "Test", IsActive = active, CreatedAt = DateTime.UtcNow, Boundary = square,
        };
        ctx.Set<District>().Add(d);
        await ctx.SaveChangesAsync();
        return d.Id;
    }
}
