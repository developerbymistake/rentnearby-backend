using System.Collections.Concurrent;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Services.Outings;

// A district and its Backend cities, by name. Each city carries the common (Atlas) key every event reader uses.
public sealed record EventDistrict(Guid Id, string Name, IReadOnlyList<TripCityInfo> Cities);

// District = null: the point is in no active district.
public sealed record EventDistrictAnswer(EventDistrict? District);

// Error = a wire type; City and DistrictId are set on success.
public sealed record EventCityAnswer(string? Error, TripCityInfo? City, Guid? DistrictId);

// Backend seed key (110000001 + file index) to the common key of the same cities.json row (Atlas: 210000001 + index).
// A row without a seed key (admin-created) has no common key and is not an event city.
public static class EventCityKeys
{
    public const long AtlasFirst = 210_000_001L;

    public static long? Common(long backendKey)
        => backendKey >= CityKeys.First && backendKey < AtlasFirst ? backendKey + (AtlasFirst - CityKeys.First) : null;

    public static long? BackendKey(long commonKey)
        => commonKey >= AtlasFirst ? commonKey - (AtlasFirst - CityKeys.First) : null;

    public static IReadOnlyList<TripCityInfo> Cities(DistrictCityList list)
        => list.Cities
            .Select(c => (Key: Common(c.BackendKey), Row: c))
            .Where(x => x.Key is not null)
            .Select(x => new TripCityInfo
            {
                CityKey = x.Key!.Value, Name = x.Row.Name, DistrictName = list.Name, StateName = list.StateName,
                Latitude = x.Row.Latitude, Longitude = x.Row.Longitude,
            })
            .ToList();
}

// The cities of a district, kept for a short time so an admin change shows up. No point of a person is ever kept.
public sealed class EventDistrictCache(TimeProvider clock)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private sealed record Entry(DateTime Until, EventDistrict District);

    private readonly ConcurrentDictionary<Guid, Entry> _byDistrict = new();

    public async Task<EventDistrict?> GetAsync(Guid districtId, IDistrictAreas districts, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (_byDistrict.TryGetValue(districtId, out var entry) && entry.Until > now) return entry.District;
        var list = await districts.CitiesAsync(districtId, ct);
        if (list is null)
        {
            _byDistrict.TryRemove(districtId, out _);
            return null;
        }
        var district = new EventDistrict(list.Id, list.Name, EventCityKeys.Cities(list));
        _byDistrict[districtId] = new Entry(now + Ttl, district);
        return district;
    }
}

// The own-district rule of an event: the venue is a Backend city of the district of the creator's device point (used once,
// never stored, never logged). No Atlas list is read; an unresolved district is never replaced by another one.
public sealed class EventCityRule(IDistrictAreas districts, EventDistrictCache cache)
{
    public async Task<EventDistrictAnswer> OfPointAsync(double latitude, double longitude, CancellationToken ct = default)
    {
        var id = await districts.ContainingAsync(latitude, longitude, ct);
        return new EventDistrictAnswer(id is { } d ? await cache.GetAsync(d, districts, ct) : null);
    }

    public async Task<EventCityAnswer> CheckAsync(double latitude, double longitude, long cityKey, CancellationToken ct = default)
        => Decide(await OfPointAsync(latitude, longitude, ct), cityKey);

    public static EventCityAnswer Decide(EventDistrictAnswer answer, long cityKey)
    {
        var city = answer.District?.Cities.FirstOrDefault(c => c.CityKey == cityKey);
        return city is null
            ? new EventCityAnswer(SocialErrorTypes.PlaceOutsideCity, null, null)
            : new EventCityAnswer(null, city, answer.District!.Id);
    }
}
