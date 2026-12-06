using NetTopologySuite.Geometries;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Support.Outings;

// Two square districts with Backend city rows: "Nainital" holds Nainital, Haldwani and a keyless admin city, "Almora" holds Almora.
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

    // Backend seed key of a common (Atlas) key: the same cities.json row.
    public static long Seed(long common) => common - (EventCityKeys.AtlasFirst - CityKeys.First);

    // A row without a seed key (admin-created) must never be listed.
    public const long AdminCityKey = 0;

    public sealed class Districts : IDistrictAreas
    {
        private readonly DistrictArea[] _areas =
        [
            new(NainitalDistrict, "Nainital", Square(79.3, 29.1, 79.6, 29.5)),
            new(AlmoraDistrict, "Almora", Square(79.6, 29.5, 79.9, 29.8)),
        ];

        private readonly Dictionary<Guid, DistrictCityList> _lists = new()
        {
            [NainitalDistrict] = new(NainitalDistrict, "Nainital", "Uttarakhand",
            [
                new(Seed(Haldwani), "Haldwani", 29.22, 79.51),
                new(Seed(FakeCityCatalog.Nainital), "Nainital", 29.38, 79.45),
                new(AdminCityKey, "Admin village", 29.3, 79.4),
            ]),
            [AlmoraDistrict] = new(AlmoraDistrict, "Almora", "Uttarakhand", [new(Seed(FakeCityCatalog.Almora), "Almora", 29.6, 79.66)]),
        };

        public int Finds;
        public int Lists;
        public HashSet<Guid> Inactive { get; } = [];

        public Task<DistrictCityList?> CitiesAsync(Guid districtId, CancellationToken ct = default)
        {
            Lists++;
            return Task.FromResult(Inactive.Contains(districtId) ? null : _lists.GetValueOrDefault(districtId));
        }

        public Task<Guid?> ContainingAsync(double latitude, double longitude, CancellationToken ct = default)
            => Task.FromResult(_areas.Where(a => a.Boundary.Contains(new Point(longitude, latitude) { SRID = 4326 }))
                .Select(a => (Guid?)a.Id).FirstOrDefault());

        public Task<DistrictArea?> FindAsync(Guid districtId, CancellationToken ct = default)
        {
            Finds++;
            return Task.FromResult(_areas.FirstOrDefault(a => a.Id == districtId));
        }
    }

    public static EventCityRule Rule(Districts? districts = null, TimeProvider? clock = null)
        => new(districts ?? new Districts(), new EventDistrictCache(clock ?? TimeProvider.System));
}
