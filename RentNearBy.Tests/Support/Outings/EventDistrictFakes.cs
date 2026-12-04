using NetTopologySuite.Geometries;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Support.Outings;

// Two square districts: "Nainital" holds Nainital (with spots) and Haldwani (no spot, NotReady), "Almora" holds Almora.
public static class EventDistrictFakes
{
    public const long Haldwani = 210000009;
    public static readonly Guid NainitalDistrict = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static readonly Guid AlmoraDistrict = Guid.Parse("22222222-2222-4222-8222-222222222222");

    public static Polygon Square(double minLng, double minLat, double maxLng, double maxLat)
        => new(new LinearRing([
            new Coordinate(minLng, minLat), new Coordinate(maxLng, minLat), new Coordinate(maxLng, maxLat),
            new Coordinate(minLng, maxLat), new Coordinate(minLng, minLat),
        ])) { SRID = 4326 };

    private static TripCityInfo City(long key, string name, double lat, double lng, int spots, bool popular = false) => new()
    {
        CityKey = key, Name = name, StateName = "Uttarakhand", Latitude = lat, Longitude = lng, SpotCount = spots,
        IsPopularDestination = popular, Status = spots > 0 ? TripSpotStatuses.Ready : TripSpotStatuses.NotReady,
    };

    public sealed class Catalog(bool available = true) : ITripCityCatalog
    {
        private readonly TripCityCatalogSnapshot _snapshot = new()
        {
            Version = "1",
            Cities =
            [
                City(FakeCityCatalog.Almora, "Almora", 29.6, 79.66, 5),
                City(Haldwani, "Haldwani", 29.22, 79.51, 0),
                City(FakeCityCatalog.Nainital, "Nainital", 29.38, 79.45, 22, popular: true),
            ],
        };

        public Task<TripCityCatalogSnapshot?> GetAsync(CancellationToken ct = default)
            => Task.FromResult(available ? _snapshot : null);

        public Task<(bool Available, TripCityInfo? City)> FindAsync(long cityKey, CancellationToken ct = default)
            => Task.FromResult((available, _snapshot.Cities.FirstOrDefault(c => c.CityKey == cityKey)));

        public Task InvalidateAsync() => Task.CompletedTask;
    }

    public sealed class Districts : IDistrictAreas
    {
        private readonly DistrictArea[] _areas =
        [
            new(NainitalDistrict, "Nainital", Square(79.3, 29.1, 79.6, 29.5)),
            new(AlmoraDistrict, "Almora", Square(79.6, 29.5, 79.9, 29.8)),
        ];

        public int Finds;

        public Task<Guid?> ContainingAsync(double latitude, double longitude, CancellationToken ct = default)
            => Task.FromResult(_areas.Where(a => a.Boundary.Contains(new Point(longitude, latitude) { SRID = 4326 }))
                .Select(a => (Guid?)a.Id).FirstOrDefault());

        public Task<DistrictArea?> FindAsync(Guid districtId, CancellationToken ct = default)
        {
            Finds++;
            return Task.FromResult(_areas.FirstOrDefault(a => a.Id == districtId));
        }
    }

    public static EventCityRule Rule(Districts? districts = null, bool catalog = true, TimeProvider? clock = null)
        => new(new Catalog(catalog), districts ?? new Districts(), new EventDistrictCache(clock ?? TimeProvider.System));
}
