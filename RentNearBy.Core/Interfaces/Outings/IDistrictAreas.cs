using NetTopologySuite.Geometries;

namespace RentNearBy.Core.Interfaces.Outings;

public sealed record DistrictArea(Guid Id, string Name, Geometry Boundary);

// A row of the Backend Cities table (key = the Backend seed key, 110000001 + file index).
public sealed record DistrictCityRow(long BackendKey, string Name, double Latitude, double Longitude);

public sealed record DistrictCityList(Guid Id, string Name, string StateName, IReadOnlyList<DistrictCityRow> Cities);

// The district polygons the own-district rule of an event reads.
public interface IDistrictAreas
{
    // The active district containing the point (the /locations/context query), or null.
    Task<Guid?> ContainingAsync(double latitude, double longitude, CancellationToken ct = default);

    Task<DistrictArea?> FindAsync(Guid districtId, CancellationToken ct = default);

    // The Backend's own cities of an ACTIVE district (seeded rows with a key and a point), by name; null = no such active district.
    Task<DistrictCityList?> CitiesAsync(Guid districtId, CancellationToken ct = default);
}
