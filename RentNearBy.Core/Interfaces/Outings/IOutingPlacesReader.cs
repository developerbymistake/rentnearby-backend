namespace RentNearBy.Core.Interfaces.Outings;

// One stored place of a plan (server snapshot of the Atlas spot). Day = the optional manual day 1..6.
public sealed record OutingPlace(string SpotId, string Name, string Category, double Latitude, double Longitude, string? ImageUrl, int? Day);

// All = display order (Position, Id). HasDays = at least one place carries a manual day.
public sealed record OutingPlaces(IReadOnlyList<OutingPlace> All, bool HasDays)
{
    public static readonly OutingPlaces Empty = new([], false);
}

// The places of one plan for the taxi and stay lanes (driver list, stay ranking, enquiry context). ONE indexed read
// (ix_tripplaces_trip_order); an event has none. No access check: the caller already holds its role.
public interface IOutingPlacesReader
{
    Task<OutingPlaces> ReadAsync(Guid tripId, CancellationToken ct = default);
}
