using NetTopologySuite.Geometries;

namespace RentNearBy.Core.Interfaces.Outings;

public sealed record DistrictArea(Guid Id, string Name, Geometry Boundary);

// The district polygons the own-district rule of an event reads.
public interface IDistrictAreas
{
    // The active district containing the point (the /locations/context query), or null.
    Task<Guid?> ContainingAsync(double latitude, double longitude, CancellationToken ct = default);

    Task<DistrictArea?> FindAsync(Guid districtId, CancellationToken ct = default);
}
