using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// Own district = the stored id of the viewer's last device point; a point or a catalog city centre resolves through
// IUnitOfWork.Districts.FindActiveContainingAsync (the same predicate as /locations/context). {id, name} per city key and per
// district id are kept for 1 hour in the process memo, so a warm request runs no statement. A city that is not live, a
// catalog that is down and an unknown district id are never memoised.
public sealed class OwnDistrictResolver(ITripCityCatalog catalog, IUnitOfWork unitOfWork, ApplicationDbContext db, IMemoryCache memo) : IOwnDistrict
{
    public static readonly TimeSpan MemoTtl = TimeSpan.FromHours(1);

    public static string CityKey(long cityKey) => "owndistrict:c:" + cityKey;

    public static string DistrictKey(Guid districtId) => "owndistrict:d:" + districtId.ToString("N");

    public async Task<DistrictAnswer> OfViewerAsync(Guid? ownDistrictId, CancellationToken ct = default)
        => ownDistrictId is { } id && await FindActiveAsync(id, ct) is { } district
            ? new DistrictAnswer(DistrictLookup.Found, district, null)
            : new DistrictAnswer(DistrictLookup.NoOwnDistrict, null, null);

    public async Task<DistrictRefDto?> OfPointAsync(double latitude, double longitude, CancellationToken ct = default)
        => await unitOfWork.Districts.FindActiveContainingAsync(latitude, longitude) is { } id ? await FindActiveAsync(id, ct) : null;

    public async Task<DistrictAnswer> OfCityAsync(long cityKey, CancellationToken ct = default)
    {
        if (memo.TryGetValue(CityKey(cityKey), out DistrictRefDto? known))
            return known is null
                ? new DistrictAnswer(DistrictLookup.NoDistrict, null, cityKey)
                : new DistrictAnswer(DistrictLookup.Found, known, cityKey);

        var (available, city) = await catalog.FindAsync(cityKey, ct);
        if (city is null)
        {
            // An event city need not be live in Atlas: its Backend row (same cities.json row) knows the district.
            if (await OfBackendCityAsync(cityKey, ct) is { } own)
                return new DistrictAnswer(DistrictLookup.Found, own, cityKey);
            return new DistrictAnswer(available ? DistrictLookup.UnknownCity : DistrictLookup.CatalogUnavailable, null, cityKey);
        }

        var id = await unitOfWork.Districts.FindActiveContainingAsync(city.Latitude, city.Longitude);
        var district = id is { } found ? await FindActiveAsync(found, ct) : null;
        memo.Set(CityKey(cityKey), district, MemoTtl);
        return district is null
            ? new DistrictAnswer(DistrictLookup.NoDistrict, null, cityKey)
            : new DistrictAnswer(DistrictLookup.Found, district, cityKey);
    }

    private async Task<DistrictRefDto?> OfBackendCityAsync(long commonKey, CancellationToken ct)
    {
        if (EventCityKeys.BackendKey(commonKey) is not { } backendKey) return null;
        var districtId = await db.Set<City>().AsNoTracking()
            .Where(c => c.CityKey == backendKey)
            .Select(c => (Guid?)c.DistrictId)
            .FirstOrDefaultAsync(ct);
        return districtId is { } id ? await FindActiveAsync(id, ct) : null;
    }

    public async Task<DistrictRefDto?> FindActiveAsync(Guid districtId, CancellationToken ct = default)
    {
        if (memo.TryGetValue(DistrictKey(districtId), out DistrictRefDto? known)) return known;
        // Projected: the boundary polygon is never loaded.
        var district = await db.Set<District>().AsNoTracking()
            .Where(d => d.Id == districtId && d.IsActive)
            .Select(d => new DistrictRefDto { Id = d.Id, Name = d.Name })
            .FirstOrDefaultAsync(ct);
        // Only real districts are kept: a caller-sent unknown id never grows the memo.
        if (district is not null) memo.Set(DistrictKey(districtId), district, MemoTtl);
        return district;
    }
}
