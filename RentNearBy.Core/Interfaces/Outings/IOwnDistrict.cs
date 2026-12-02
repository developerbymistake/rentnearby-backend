using RentNearBy.Core.DTOs.Outings;

namespace RentNearBy.Core.Interfaces.Outings;

public enum DistrictLookup
{
    // District = {id, name}.
    Found,
    // The city is known and lies in no active district.
    NoDistrict,
    // OfViewerAsync only: the viewer has no stored own district, or it is no longer active.
    NoOwnDistrict,
    // The city key is not in the live catalog.
    UnknownCity,
    // The city catalog cannot be read right now.
    CatalogUnavailable,
}

// CityKey = the city the lookup was made for (OfCityAsync); null for the viewer's own district.
public sealed record DistrictAnswer(DistrictLookup State, DistrictRefDto? District, long? CityKey)
{
    public bool Found => State == DistrictLookup.Found;

    // True only when both lookups found a district and it is the same one.
    public bool SameDistrictAs(DistrictAnswer other) => Found && other.Found && District!.Id == other.District!.Id;
}

// The viewer's OWN district = the active district of his current location: UserProfiles.OwnDistrictId, written only by the
// server from the device point of PUT /social/me/event-city (6 hour change rule). Never UserProfiles.LastDistrictId: the
// phone sends that id. {id, name} per district id is memoised (1 hour): no statement per request once warm.
public interface IOwnDistrict
{
    // ownDistrictId = UserProfiles.OwnDistrictId of the caller, read by the caller in its head statement (MeHead.Profile).
    Task<DistrictAnswer> OfViewerAsync(Guid? ownDistrictId, CancellationToken ct = default);

    // The active district that contains a device point (the /locations/context predicate); null = outside every active district.
    Task<DistrictRefDto?> OfPointAsync(double latitude, double longitude, CancellationToken ct = default);

    // The district of a catalog city (teleport by cityKey).
    Task<DistrictAnswer> OfCityAsync(long cityKey, CancellationToken ct = default);

    // An ACTIVE district by id ({id, name}); null = unknown or inactive (400 InvalidArea). Memoised like the lookups above.
    Task<DistrictRefDto?> FindActiveAsync(Guid districtId, CancellationToken ct = default);
}
