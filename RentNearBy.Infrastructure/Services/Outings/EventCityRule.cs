using System.Collections.Concurrent;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Services.Outings;

// A district and the live catalog cities inside its polygon, in catalog order.
public sealed record EventDistrict(Guid Id, string Name, IReadOnlyList<TripCityInfo> Cities);

// Available = false: no Atlas city list right now. District = null: the point is in no active district.
public sealed record EventDistrictAnswer(bool Available, EventDistrict? District);

// Error = a wire type; City and DistrictId are set on success.
public sealed record EventCityAnswer(string? Error, TripCityInfo? City, Guid? DistrictId);

// Which catalog cities lie in a district: computed once per district and catalog version, kept for a short time so a
// boundary change by the admin shows up. No point of a person is ever kept.
public sealed class EventDistrictCache(TimeProvider clock)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private sealed record Entry(string Version, DateTime Until, string Name, HashSet<long> Keys);

    private readonly ConcurrentDictionary<Guid, Entry> _byDistrict = new();

    public async Task<EventDistrict?> GetAsync(
        Guid districtId, TripCityCatalogSnapshot catalog, IDistrictAreas districts, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!_byDistrict.TryGetValue(districtId, out var entry) || entry.Version != catalog.Version || entry.Until <= now)
        {
            var area = await districts.FindAsync(districtId, ct);
            if (area is null) return null;
            var shape = PreparedGeometryFactory.Prepare(area.Boundary);
            var keys = catalog.Cities
                .Where(c => shape.Contains(new Point(c.Longitude, c.Latitude) { SRID = 4326 }))
                .Select(c => c.CityKey)
                .ToHashSet();
            entry = new Entry(catalog.Version, now + Ttl, area.Name, keys);
            _byDistrict[districtId] = entry;
        }

        return new EventDistrict(districtId, entry.Name, catalog.Cities.Where(c => entry.Keys.Contains(c.CityKey)).ToList());
    }
}

// The own-district rule of an event: the venue is a live catalog city inside the district of the creator's device point
// (used once, never stored, never logged).
public sealed class EventCityRule(ITripCityCatalog catalog, IDistrictAreas districts, EventDistrictCache cache)
{
    public async Task<EventDistrictAnswer> OfPointAsync(double latitude, double longitude, CancellationToken ct = default)
    {
        var snapshot = await catalog.GetAsync(ct);
        if (snapshot is null) return new EventDistrictAnswer(false, null);
        var id = await districts.ContainingAsync(latitude, longitude, ct);
        return new EventDistrictAnswer(true, id is { } d ? await cache.GetAsync(d, snapshot, districts, ct) : null);
    }

    public async Task<EventCityAnswer> CheckAsync(double latitude, double longitude, long cityKey, CancellationToken ct = default)
        => Decide(await OfPointAsync(latitude, longitude, ct), cityKey);

    public static EventCityAnswer Decide(EventDistrictAnswer answer, long cityKey)
    {
        if (!answer.Available) return new EventCityAnswer(SocialErrorTypes.CityCatalogUnavailable, null, null);
        var city = answer.District?.Cities.FirstOrDefault(c => c.CityKey == cityKey);
        return city is null
            ? new EventCityAnswer(SocialErrorTypes.PlaceOutsideCity, null, null)
            : new EventCityAnswer(null, city, answer.District!.Id);
    }
}
