using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Services.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// T1 pieces that need no database: seats, the switch flag, the pool and same-city rules in the SQL, sort, and the cache.
public class TaxiPickupPlacesTests
{
    private static readonly TaxiPickupLists NoLists = new([], [], 0);

    internal static Trip Plan(string kind = OutingKinds.Plan) => new()
    {
        Id = Guid.NewGuid(), Kind = kind, CityKey = 210000001, CityName = "Nainital",
        DateMode = kind == OutingKinds.Plan ? OutingDateModes.Exact : null,
        StartDate = kind == OutingKinds.Plan ? new DateOnly(2026, 12, 12) : new DateOnly(2026, 12, 7),
        EndDate = kind == OutingKinds.Plan ? new DateOnly(2026, 12, 14) : new DateOnly(2026, 12, 7),
        EventAt = kind == OutingKinds.Event ? new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc) : null,
        PlaceName = kind == OutingKinds.Event ? "Tallital Boat Club" : null,
    };

    private sealed class Resolver(params (long Key, string Name, double Lat, double Lng)[] cities) : ICityResolver
    {
        public double BoxKm => 25;
        public Task<CityPin> ResolveAsync(double lat, double lng) => throw new NotSupportedException();
        public Task<CityPin> FindAsync(long cityKey)
        {
            var c = cities.FirstOrDefault(x => x.Key == cityKey);
            return Task.FromResult(c.Name is null
                ? new CityPin(false, null)
                : new CityPin(true, new TripCityInfo { CityKey = c.Key, Name = c.Name, Latitude = c.Lat, Longitude = c.Lng }));
        }
        public Task<IReadOnlyList<T>> FilterAsync<T>(IEnumerable<T> items, Func<T, (double Lat, double Lng)?> point, long cityKey) => throw new NotSupportedException();
        public Task WarmAsync(double lat, double lng) => Task.CompletedTask;
    }

    private sealed class FakeStore : ITaxiPickupCacheStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public long Generation { get; set; }
        public bool Down { get; set; }
        public int Gets { get; private set; }
        private void Check() { if (Down) throw new TimeoutException("redis down"); }
        public Task<long> GenerationAsync() { Check(); return Task.FromResult(Generation); }
        public Task<string?> GetAsync(string key) { Check(); Gets++; return Task.FromResult(Values.GetValueOrDefault(key)); }
        public Task SetAsync(string key, string value, TimeSpan ttl) { Check(); Values[key] = value; return Task.CompletedTask; }
        public Task BumpAsync() { Check(); Generation++; return Task.CompletedTask; }
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(4, 4)]
    [InlineData(5, 6)]
    [InlineData(6, 6)]
    [InlineData(7, 7)]
    [InlineData(8, 12)]
    [InlineData(12, 12)]
    public void Suggested_seats_by_travellers(int travellers, int seats)
    {
        var dto = TaxiPickupPlaces.ToDto(NoLists, Plan(), true, travellers, 0);
        Assert.Equal(seats, dto.SuggestedSeats);
        Assert.Equal(travellers, dto.Travellers);
    }

    [Fact]
    public void Same_city_route_is_not_a_pickup()
    {
        Assert.Contains("rt.\"FromCityKey\" <> rt.\"ToCityKey\"", TaxiPickupPlaces.FromCitiesSql);
        Assert.Contains("rt.\"FromCityKey\" IS NOT NULL", TaxiPickupPlaces.FromCitiesSql);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Paused_flag_follows_the_switch(bool switchOn, bool paused)
        => Assert.Equal(paused, TaxiPickupPlaces.ToDto(NoLists, Plan(), switchOn, 2, 0).Paused);

    [Theory]
    [InlineData("RingReadyAt")]
    [InlineData("RingNotificationsOn")]
    [InlineData("RingMissStreak")]
    [InlineData("DeviceTokens")]
    public void Lists_and_counts_ignore_ring_readiness(string ringFragment)
    {
        Assert.Contains(TaxiCandidateQuery.ListRule, TaxiPickupPlaces.FromCitiesSql);
        Assert.Contains(TaxiCandidateQuery.ListRule, TaxiPickupPlaces.DriversToCitySql);
        Assert.DoesNotContain(ringFragment, TaxiCandidateQuery.ListRule);
        Assert.DoesNotContain(ringFragment, TaxiPickupPlaces.FromCitiesSql);
        Assert.DoesNotContain(ringFragment, TaxiPickupPlaces.DriversToCitySql);
    }

    [Fact]
    public void List_rule_keeps_approved_available_live_drivers_of_an_active_district()
    {
        Assert.Contains($"l.\"Status\" = '{TaxiStatuses.Approved}'", TaxiCandidateQuery.ListRule);
        Assert.Contains("l.\"IsAvailable\"", TaxiCandidateQuery.ListRule);
        Assert.Contains("NOT l.\"IsDeleted\"", TaxiCandidateQuery.ListRule);
        Assert.Contains("d.\"IsActive\"", TaxiCandidateQuery.ListRule);
    }

    [Fact]
    public void Matcher_rule_is_the_list_rule_plus_ring_readiness()
    {
        Assert.Contains(TaxiCandidateQuery.ListRule, TaxiCandidateQuery.StaticRule);
        Assert.Contains(TaxiCandidateQuery.RingRule, TaxiCandidateQuery.StaticRule);
        Assert.Contains("l.\"RingReadyAt\" IS NULL", TaxiCandidateQuery.RingRule);
        Assert.Contains("l.\"RingNotificationsOn\"", TaxiCandidateQuery.RingRule);
        Assert.Contains($"l.\"RingMissStreak\" < {TaxiDispatchRules.RingMissLimit}", TaxiCandidateQuery.RingRule);
        Assert.Contains("\"DeviceTokens\"", TaxiCandidateQuery.RingRule);
        foreach (var sql in new[] { TaxiCandidateQuery.PoolSql, TaxiCandidateQuery.CandidatesSql, TaxiCandidateQuery.RemainingSql, TaxiCandidateQuery.EnsureDispatchStatesSql })
            Assert.Contains(TaxiCandidateQuery.StaticRule, sql);
    }

    [Fact]
    public async Task Static_bump_without_redis_does_nothing()
        => await TaxiPickupPlaces.BumpAsync(null);

    [Fact]
    public void Plan_dto_carries_the_city_the_dates_both_lists_and_the_places_count()
    {
        var lists = new TaxiPickupLists([new TaxiPickupPlace(1, "Kathgodam", 6)], [new TaxiPickupPlace(1, "Kathgodam", 6)], 15);
        var dto = TaxiPickupPlaces.ToDto(lists, Plan(), true, 3, 2);
        Assert.Equal(("plan", 210000001L, "Nainital"), (dto.Kind, dto.City.CityKey, dto.City.Name));
        Assert.Equal((new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 14)), (dto.DateFrom, dto.DateTo));
        Assert.Equal(("Kathgodam", 6), (dto.Pickup[0].Name, dto.Pickup[0].Drivers));
        Assert.Single(dto.Drop);
        Assert.Equal((15, 2), (dto.SightseeingDrivers, dto.PlacesCount));
        Assert.Null(dto.EventAt);
        Assert.Equal([4, 6, 7, 12], dto.SeatOptions);
        Assert.Equal(12, dto.MaxTravellers);
    }

    [Fact]
    public void Event_dto_has_no_drop_list_and_carries_the_time_and_place()
    {
        var lists = new TaxiPickupLists([new TaxiPickupPlace(1, "Kathgodam", 3)], [new TaxiPickupPlace(1, "Kathgodam", 3)], 5);
        var dto = TaxiPickupPlaces.ToDto(lists, Plan(OutingKinds.Event), true, 4, 3);
        Assert.Equal("event", dto.Kind);
        Assert.Empty(dto.Drop);
        Assert.Equal((0, 0), (dto.SightseeingDrivers, dto.PlacesCount));
        Assert.Equal((new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 7)), (dto.DateFrom, dto.DateTo));
        Assert.Equal(("Tallital Boat Club", (DateTime?)new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc)), (dto.EventPlace, dto.EventAt));
    }

    [Fact]
    public void Plan_dto_equals_the_contract_sample()
    {
        var lists = new TaxiPickupLists([new TaxiPickupPlace(6377270, "Kathgodam", 6), new TaxiPickupPlace(2552100, "Haldwani", 9)],
            [new TaxiPickupPlace(6377270, "Kathgodam", 6), new TaxiPickupPlace(2552100, "Haldwani", 9)], 15);
        var trip = Plan();
        trip.CityKey = 632970;
        trip.StartDate = new DateOnly(2026, 12, 18);
        trip.EndDate = new DateOnly(2026, 12, 21);
        TaxiDriverViewsTests.AssertEqualsSample("pickup_places.json", TaxiPickupPlaces.ToDto(lists, trip, true, 2, 4));
    }

    [Fact]
    public async Task Lists_are_sorted_by_distance_from_the_trip_city_then_name()
    {
        var resolver = new Resolver((10, "Nainital", 29.39, 79.45), (1, "Zeta Far", 30.5, 79.5), (2, "Alpha Mid", 29.8, 79.5),
            (3, "Beta Near", 29.4, 79.46), (4, "Aaa Near", 29.4, 79.46));
        var rows = new[] { Row(1), Row(2), Row(3), Row(4) };
        var lists = await TaxiPickupPlaces.BuildAsync(resolver, rows, [], 0, firstCityKey: 10, lastCityKey: 10);
        Assert.Equal(["Aaa Near", "Beta Near", "Alpha Mid", "Zeta Far"], lists.Pickup.Select(p => p.Name));
    }

    private static TaxiPickupPlaces.FromCityRow Row(long key) => new() { CityKey = key, Drivers = 1 };

    [Fact]
    public async Task Cache_hit_skips_the_database_until_the_generation_moves()
    {
        var store = new FakeStore();
        var cache = new TaxiPickupCache(store);
        var loads = 0;
        Task<int> Load() { loads++; return Task.FromResult(7); }

        Assert.Equal(7, await cache.GetOrLoadAsync("cnt", 5, Load));
        Assert.Equal(7, await cache.GetOrLoadAsync("cnt", 5, Load));
        Assert.Equal(1, loads);

        await cache.BumpAsync();
        Assert.Equal(7, await cache.GetOrLoadAsync("cnt", 5, Load));
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task Redis_down_falls_back_to_the_database()
    {
        var store = new FakeStore { Down = true };
        var cache = new TaxiPickupCache(store);
        var loads = 0;

        var value = await cache.GetOrLoadAsync("cnt", 5, () => { loads++; return Task.FromResult(3); });
        await cache.BumpAsync();

        Assert.Equal(3, value);
        Assert.Equal(1, loads);
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task Missing_store_means_the_database_answers_every_time()
    {
        var cache = new TaxiPickupCache(null);
        var loads = 0;
        for (var i = 0; i < 3; i++) await cache.GetOrLoadAsync("cnt", 5, () => { loads++; return Task.FromResult(1); });
        Assert.Equal(3, loads);
        await cache.BumpAsync();
    }

    [Fact]
    public async Task A_broken_cache_entry_is_a_miss()
    {
        var store = new FakeStore();
        store.Values[TaxiPickupCache.KeyOf("cnt", 0, 5)] = "not json";
        var value = await new TaxiPickupCache(store).GetOrLoadAsync("cnt", 5, () => Task.FromResult(9));
        Assert.Equal(9, value);
    }

    [Fact]
    public async Task Rows_survive_the_cache_round_trip()
    {
        var store = new FakeStore();
        var cache = new TaxiPickupCache(store);
        await cache.GetOrLoadAsync("from", 5, () => Task.FromResult(new List<TaxiPickupPlaces.FromCityRow> { Row(1), Row(2) }));
        var hit = await cache.GetOrLoadAsync("from", 5, () => Task.FromResult(new List<TaxiPickupPlaces.FromCityRow>()));
        Assert.Equal([1L, 2L], hit.Select(r => r.CityKey));
    }
}
