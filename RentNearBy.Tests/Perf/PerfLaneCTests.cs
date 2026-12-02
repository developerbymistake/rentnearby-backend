using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Owner.Be1;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using RentNearBy.Tests.Nearby;
using RentNearBy.Tests.Support;
using RentNearBy.Tests.Support.Owner;
using RentNearBy.Tests.TaxiAvailability;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Perf;

// Lane PERF-C (FIX_PLAN F-10, F-13, F-14, F-15, F-16, F-29): pure parts and source guards.
public class PerfLaneCTests
{
    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([CompletionCounterGuardTests.Root(), .. parts]));

    // ---------- F-13: per-district taxi availability key ----------

    [Fact]
    public void Bump_keys_are_the_global_key_plus_each_district_once()
    {
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        var keys = ListingCacheKeys.TaxiAvailBumpKeys([x, null, x, y]);
        Assert.Equal([ListingCacheKeys.TaxiAvailGen, ListingCacheKeys.TaxiAvailGenOf(x), ListingCacheKeys.TaxiAvailGenOf(y)], keys);
        Assert.Equal([ListingCacheKeys.TaxiAvailGen], ListingCacheKeys.TaxiAvailBumpKeys([null]));
        Assert.Equal($"taxis:avail:gen:{x:N}", ListingCacheKeys.TaxiAvailGenOf(x));
        Assert.StartsWith("taxis:", ListingCacheKeys.TaxiAvailGenOf(x));
    }

    [Fact]
    public async Task Day_off_or_calendar_save_in_X_moves_X_and_the_global_key_not_Y()
    {
        var redis = new CountingKvRedis();
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();

        await TaxiCalendarHandlers.BumpAvailabilityAsync(redis.Connection, x);

        Assert.Equal(1, redis.Gen(ListingCacheKeys.TaxiAvailGen));
        Assert.Equal(1, redis.Gen(ListingCacheKeys.TaxiAvailGenOf(x)));
        Assert.Equal(0, redis.Gen(ListingCacheKeys.TaxiAvailGenOf(y)));
    }

    [Fact]
    public void Day_off_and_calendar_writes_pass_the_listing_district()
    {
        var dayOff = Src("RentNearBy.Api", "Handlers", "Owner", "Be1", "TaxiDayOffHandlers.cs");
        Assert.Contains("district = ctx.DistrictId;", dayOff);
        Assert.Contains("if (saved) await TaxiCalendarHandlers.BumpAvailabilityAsync(redis, district);", dayOff);
        Assert.DoesNotContain("[ListingCacheKeys.TaxiAvailGen]", dayOff);
    }

    [Fact]
    public async Task Local_browse_of_Y_survives_a_bump_in_X_and_misses_after_a_bump_in_Y()
    {
        var redis = new CountingKvRedis();
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        var key = TaxiCache.LocalKey(y, null, null, 20);

        var (_, gen) = await FeedCache.ReadManyAsync(redis.Connection, key, TaxiCache.LocalGenKeys(y));
        await FeedCache.WriteAsync(redis.Connection, key, gen, "[]", TimeSpan.FromMinutes(1));

        await TaxiCalendarHandlers.BumpAvailabilityAsync(redis.Connection, x);
        Assert.Equal("[]", (await FeedCache.ReadManyAsync(redis.Connection, key, TaxiCache.LocalGenKeys(y))).Payload);

        await TaxiCalendarHandlers.BumpAvailabilityAsync(redis.Connection, y);
        Assert.Null((await FeedCache.ReadManyAsync(redis.Connection, key, TaxiCache.LocalGenKeys(y))).Payload);
    }

    [Fact]
    public void Local_browse_reads_its_district_keys_and_the_district_free_readers_keep_the_global_key()
    {
        var d = Guid.NewGuid();
        Assert.Equal([ListingCacheKeys.TaxiGen(d), ListingCacheKeys.TaxiAvailGenOf(d)], TaxiCache.LocalGenKeys(d));
        Assert.DoesNotContain(ListingCacheKeys.TaxiAvailGen, TaxiCache.LocalGenKeys(d));

        var taxi = Src("RentNearBy.Api", "Handlers", "TaxiHandlers.cs");
        Assert.Contains("ReadPageCacheAsync(redis, cacheKey, TaxiCache.LocalGenKeys(districtGuid))", taxi);
        Assert.Contains("[TaxiCache.SearchGenKey, TaxiCache.AvailGenKey]", taxi);
        Assert.Contains("[RentNearBy.Infrastructure.Services.TripSupplyCache.AllGenKey, TaxiCache.AvailGenKey]", taxi);
        Assert.Contains(ListingCacheKeys.TaxiAvailGen, PopularRouteReader.GenKeys);
        Assert.Contains(ListingCacheKeys.TaxiAvailGen, RouteFeedCache.GenKeys);
    }

    [Fact]
    public void A_confirmed_taxi_lead_moving_state_yields_its_listing_for_the_district_lookup()
    {
        using var db = TrackerContext.Create();
        var e = TrackerContext.Attach(db, TripEnquiryKinds.Taxi, TripEnquiryStatuses.ConfirmedByBoth);
        e.Status = TripEnquiryStatuses.CancelledByTraveller;
        Assert.Equal([e.ListingId], TaxiAvailabilityBumpInterceptor.MovedListingIds(db));

        var district = Guid.NewGuid();
        Assert.Equal([ListingCacheKeys.TaxiAvailGen, ListingCacheKeys.TaxiAvailGenOf(district)], TaxiAvailabilityBumpInterceptor.BumpKeys([district]));
        Assert.Equal([ListingCacheKeys.TaxiAvailGen], TaxiAvailabilityBumpInterceptor.BumpKeys([]));
    }

    [Fact]
    public void An_untouched_lead_yields_no_listing()
    {
        using var db = TrackerContext.Create();
        TrackerContext.Attach(db, TripEnquiryKinds.Taxi, TripEnquiryStatuses.ConfirmedByBoth);
        TrackerContext.Attach(db, TripEnquiryKinds.Stay, TripEnquiryStatuses.Asked).Status = TripEnquiryStatuses.Closed;
        Assert.Empty(TaxiAvailabilityBumpInterceptor.MovedListingIds(db));
    }

    // ---------- F-14: route feed first page cache ----------

    private static TaxiRouteFeedArgs Args(string? tier = null, string? token = null, double fromLat = 29.2183)
        => new(fromLat, 79.513, 29.3919, 79.4542, null, 5, tier, token, new DateOnly(2026, 12, 10), false);

    [Fact]
    public void Only_the_first_call_has_a_cache_key_and_it_holds_every_input()
    {
        Assert.NotNull(RouteFeedCache.KeyFor(Args(), null));
        Assert.Null(RouteFeedCache.KeyFor(Args(TaxiTierKeys.OnRoute), null));
        Assert.Null(RouteFeedCache.KeyFor(Args(TaxiTierKeys.InTo), null));
        Assert.Null(RouteFeedCache.KeyFor(Args(null, "p2"), null));

        var k = RouteFeedCache.Key(Args(), null);
        Assert.StartsWith("taxis:routefeed:", k);
        Assert.NotEqual(k, RouteFeedCache.Key(Args(fromLat: 29.2184), null));
        Assert.NotEqual(k, RouteFeedCache.Key(Args(), new TaxiRouteCityPair(210000001, 210000003)));
        Assert.NotEqual(k, RouteFeedCache.Key(Args() with { Cheapest = true }, null));
        Assert.NotEqual(k, RouteFeedCache.Key(Args() with { Category = "SUV" }, null));
        Assert.NotEqual(k, RouteFeedCache.Key(Args() with { PageSize = 6 }, null));
        Assert.NotEqual(k, RouteFeedCache.Key(Args() with { Day = new DateOnly(2026, 12, 11) }, null));
        Assert.Equal(TimeSpan.FromSeconds(30), RouteFeedCache.Ttl);
    }

    private static TaxiRouteFeedDto Dto() => new()
    {
        Header = new NearbyHeaderDto { CentreCityName = "Haldwani", NearestKm = 2.5 },
        Date = "2026-12-10",
        FreeCount = 3,
        Tiers =
        [
            new TaxiTierDto { Key = TaxiTierKeys.OnRoute, HeaderKey = "driversOnRoute", HasMore = true, NextToken = "p2",
                Items = [new TaxiFeedItemDto { Id = Guid.NewGuid(), DriverName = "Ravi", MatchedFare = 2500, ListedForRoute = true, LabelKey = "onRoute" }] },
            new TaxiTierDto { Key = TaxiTierKeys.InTo, HeaderKey = "taxisInTo", Collapsed = true, Header = new NearbyHeaderDto { CentreCityName = "Nainital" } },
        ],
    };

    [Fact]
    public async Task A_cached_first_page_reads_back_identical_and_a_bump_of_either_generation_is_a_miss()
    {
        var redis = new CountingKvRedis();
        var key = RouteFeedCache.Key(Args(), null);
        var dto = Dto();

        var (miss, gen) = await RouteFeedCache.ReadAsync(redis.Connection, key);
        Assert.Null(miss);
        await RouteFeedCache.WriteAsync(redis.Connection, key, gen, dto);
        var (hit, _) = await RouteFeedCache.ReadAsync(redis.Connection, key);
        Assert.Equal(JsonSerializer.Serialize(dto), JsonSerializer.Serialize(hit));

        await FeedCache.BumpAsync(redis.Connection, [ListingCacheKeys.TaxiSearchGen]);
        Assert.Null((await RouteFeedCache.ReadAsync(redis.Connection, key)).Dto);

        var (_, gen2) = await RouteFeedCache.ReadAsync(redis.Connection, key);
        await RouteFeedCache.WriteAsync(redis.Connection, key, gen2, dto);
        Assert.NotNull((await RouteFeedCache.ReadAsync(redis.Connection, key)).Dto);
        await TaxiCalendarHandlers.BumpAvailabilityAsync(redis.Connection, Guid.NewGuid());
        Assert.Null((await RouteFeedCache.ReadAsync(redis.Connection, key)).Dto);
    }

    [Fact]
    public void An_answer_made_while_cities_were_down_is_not_stored()
    {
        Assert.True(RouteFeedCache.Storable(Dto()));
        var down = Dto();
        down.Header.CitiesUnavailable = true;
        Assert.False(RouteFeedCache.Storable(down));
        var tierDown = Dto();
        tierDown.Tiers[1].Header!.CitiesUnavailable = true;
        Assert.False(RouteFeedCache.Storable(tierDown));
    }

    [Fact]
    public void Rate_limits_are_charged_before_the_cache_is_read_and_a_hit_returns_before_any_source()
    {
        var src = Src("RentNearBy.Api", "Handlers", "TaxiFeedHandlers.cs");
        var body = src[src.IndexOf("public static async Task<IResult> GetRouteFeed(", StringComparison.Ordinal)..];
        int At(string s) => body.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("$\"taxi:feed:{userId}\"") < At("RouteFeedCache.ReadAsync("));
        Assert.True(At("$\"taxi:ways:search:{userId}\"") < At("RouteFeedCache.ReadAsync("));
        Assert.True(At("if (hit != null) return OkResponse(hit);") < At("TaxiFeedComposer.RouteAsync("));
        Assert.True(At("TaxiFeedComposer.RouteAsync(") < At("RouteFeedCache.WriteAsync("));
    }

    private sealed class CountingContext : RentNearBy.Core.Interfaces.INearbyContext
    {
        public readonly List<(double Lat, double Lng)> Pins = [];
        public Task<NearbyHeaderDto> HeaderAsync(double lat, double lng, double? nearestKm, CancellationToken ct = default)
        {
            Pins.Add((lat, lng));
            return Task.FromResult(new NearbyHeaderDto { CentreCityName = "Haldwani" });
        }
        public Task<NearbyCity?> NearestCityAsync(double lat, double lng, CancellationToken ct = default) => Task.FromResult<NearbyCity?>(null);
    }

    private static async Task<(TaxiRouteFeedDto Dto, int CountCalls, CountingContext Ctx)> Route(int routeTotal, Guid[] passingIds)
    {
        var all = Enumerable.Range(0, routeTotal).Select(_ => new TaxiBrowseDto { Id = Guid.NewGuid() }).ToList();
        var ways = new TaxiWaysResultDto
        {
            AllTheWay = passingIds.Select(id => new WayDriverDto { TaxiId = id }).ToList(),
        };
        var countCalls = 0;
        var ctx = new CountingContext();
        var dto = await TaxiFeedComposer.RouteAsync(
            new TaxiRouteFeedArgs(29.2, 79.5, 29.4, 79.4, null, 5, null, null),
            (page, take) =>
            {
                var rows = all.Skip((page - 1) * take).Take(take + 1).ToList();
                return Task.FromResult<(IReadOnlyList<TaxiBrowseDto>, bool)>((rows.Take(take).ToList(), rows.Count > take));
            },
            () => Task.FromResult<TaxiWaysResultDto?>(ways),
            new FakeNearbyQuery([]), ctx, _ => Task.FromResult(new Dictionary<Guid, TaxiFeedItemDto>()),
            freeCount: ids => { countCalls++; return Task.FromResult(routeTotal + ids.Count); });
        return (dto, countCalls, ctx);
    }

    [Fact]
    public async Task Free_count_comes_from_the_fetched_rows_when_the_route_set_is_whole()
    {
        var passing = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var (dto, calls, _) = await Route(12, passing);
        Assert.Equal(0, calls);
        Assert.Equal(14, dto.FreeCount);
    }

    [Fact]
    public async Task Free_count_asks_the_database_when_the_route_set_has_more_rows()
    {
        var (dto, calls, _) = await Route(45, [Guid.NewGuid()]);
        Assert.Equal(1, calls);
        Assert.Equal(46, dto.FreeCount);
    }

    [Fact]
    public async Task The_header_is_built_once_per_distinct_pin()
    {
        var (_, _, ctx) = await Route(3, []);
        Assert.Equal(2, ctx.Pins.Count);
        Assert.Equal(2, ctx.Pins.Distinct().Count());
    }

    [Fact]
    public void Free_count_of_a_whole_route_set_counts_every_taxi_once()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var route = new[] { new TaxiBrowseDto { Id = a }, new TaxiBrowseDto { Id = b } };
        var passing = new[] { new TaxiFeedItemDto { Id = b }, new TaxiFeedItemDto { Id = Guid.NewGuid() } };
        Assert.Equal(3, TaxiFeedComposer.FreeCountOf(route, passing));
    }

    // ---------- F-15: spatial filter + keyset ----------

    [Fact]
    public void Taxi_near_browse_filters_on_the_spatial_column_and_pages_by_keyset()
    {
        var src = Src("RentNearBy.Infrastructure", "Repositories", "TaxiListingRepository.cs");
        var body = src[src.IndexOf("BrowseLocalNearAsync(", StringComparison.Ordinal)..src.IndexOf("private async Task<(IReadOnlyList<TaxiBrowseDto> Items, bool HasMore)> BrowseLocalForNeedAsync", StringComparison.Ordinal)];
        Assert.Contains("EF.Property<NetTopologySuite.Geometries.Point?>(t, \"Location\")!.IsWithinDistance(centre, meters)", body);
        Assert.DoesNotContain("t.Latitude >=", body);
        Assert.DoesNotContain("t.Longitude <=", body);
        Assert.DoesNotContain(".Skip(", body);
        Assert.True(TaxiListingRepository.NearBoxCover > Math.Sqrt(2));
        var city = Src("RentNearBy.Infrastructure", "Services", "CityResolver.cs");
        Assert.DoesNotContain("skip", city);
    }

    [Fact]
    public void Taxi_near_query_translates_to_a_circle_on_location_with_a_keyset_and_no_offset()
    {
        using var db = new RentNearBy.Infrastructure.Data.ApplicationDbContext(
            new DbContextOptionsBuilder<RentNearBy.Infrastructure.Data.ApplicationDbContext>()
                .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);
        var repo = new TaxiListingRepository(db);
        foreach (var rate in new[] { false, true })
        {
            var first = repo.NearQuery(29.2183, 79.513, 2, rate, null, new DateOnly(2026, 12, 5)).Take(500).Select(t => t.Id).ToQueryString();
            Assert.Contains("ST_DWithin(", first);
            Assert.Contains("\"Location\"", first);
            Assert.DoesNotContain("OFFSET", first);

            var next = repo.NearQuery(29.2183, 79.513, 2, rate, new TaxiNearCursor(1, 900, Guid.NewGuid()), null)
                .Take(500).Select(t => t.Id).ToQueryString();
            Assert.Contains("ST_DWithin(", next);
            Assert.Contains("COALESCE(", next);
            Assert.Contains("2147483647", next);
            Assert.Contains(rate ? "\"LocalDayRate\"" : "\"MinFare\"", next);
            Assert.Contains("\"Id\" >", next);
            Assert.DoesNotContain("OFFSET", next);
        }
    }

    [Fact]
    public void The_cover_circle_holds_every_corner_of_the_old_box()
    {
        const double R = 6371.0;
        foreach (var (lat, lng, km) in new[] { (29.2183, 79.513, 2.0), (32.24, 77.19, 5.0), (8.5, 76.9, 1.0) })
        {
            var dLat = km / R * (180.0 / Math.PI);
            var dLng = km / (R * Math.Cos(lat * Math.PI / 180.0)) * (180.0 / Math.PI);
            foreach (var (cLat, cLng) in new[] { (lat + dLat, lng + dLng), (lat - dLat, lng - dLng), (lat + dLat, lng - dLng), (lat - dLat, lng + dLng) })
                Assert.True(GeoMath.HaversineKm(lat, lng, cLat, cLng) * 1.005 <= km * TaxiListingRepository.NearBoxCover);
        }
    }

    [Fact]
    public void Taxi_cursor_fare_is_the_listed_order_with_missing_fares_last()
    {
        var t = new TaxiBrowseDto { Id = Guid.NewGuid(), PriorityRank = 2, MinFare = 900, LocalDayRate = 2500 };
        Assert.Equal(new TaxiNearCursor(2, 2500, t.Id), TaxiNearCursor.Of(t, localRateOnly: true));
        Assert.Equal(new TaxiNearCursor(2, 900, t.Id), TaxiNearCursor.Of(t, localRateOnly: false));
        Assert.Equal(int.MaxValue, TaxiNearCursor.FareOf(new TaxiBrowseDto(), false));
    }

    [Fact]
    public void Stay_cursor_is_the_sql_order_last_row_whatever_order_the_page_comes_in()
    {
        var low = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var high = Guid.Parse("ffffffff-0000-0000-0000-000000000001");
        var page = new List<StayNearbyDto>
        {
            new() { Id = high, PriorityRank = 0 },
            new() { Id = Guid.NewGuid(), PriorityRank = 5 },
            new() { Id = low, PriorityRank = 0 },
        };
        Assert.Equal(new StayNearCursor(0, high), StayNearCursor.Last(page));
        Assert.Null(StayNearCursor.Last([]));
    }

    // ---------- F-10: journey segment rows ----------

    [Fact]
    public void Segment_sql_repeats_the_partial_index_predicate_as_literals()
    {
        var sql = SavedJourneyRepository.SegmentRowsSql;
        Assert.Contains("\"Kind\" = 'Taxi'", sql);
        Assert.Contains("\"TripId\" IS NOT NULL", sql);
        Assert.Contains("\"Day\" IS NOT NULL", sql);
        Assert.Contains("\"ContextJson\" @> @probe::jsonb", sql);
        Assert.Contains("SELECT *, xmin", sql);
    }

    // ---------- F-16: batched reverse-geocode warm ----------

    [Fact]
    public async Task Fifty_cells_with_45_stored_cost_one_mget_and_five_fetches()
    {
        var redis = new CountingKvRedis();
        var cache = new CityResolveCache(new MemoryCache(new MemoryCacheOptions()), redis.Connection);
        var points = Enumerable.Range(0, 50).Select(i => (Lat: 29.0 + i * 0.01, Lng: 79.5)).ToList();
        foreach (var p in points.Take(45)) redis.Store["cityarea:v1:" + CityResolveCache.CellOf(p.Lat, p.Lng).Key] = "Haldwani";

        await cache.WarmManyAsync(points);
        var fetches = 0;
        foreach (var p in points)
            await cache.GetOrFetchAsync(p.Lat, p.Lng, (_, _) => { Interlocked.Increment(ref fetches); return Task.FromResult<string?>("X"); });

        Assert.Equal(1, redis.Count("MGET"));
        Assert.Equal(5, redis.Count("GET"));
        Assert.Equal(5, fetches);
    }

    [Fact]
    public async Task Two_concurrent_lookups_of_one_cold_cell_fetch_once()
    {
        var cache = new CityResolveCache(new MemoryCache(new MemoryCacheOptions()));
        var gate = new TaskCompletionSource<string?>();
        var fetches = 0;
        Task<string?> Fetch(double a, double b) { Interlocked.Increment(ref fetches); return gate.Task; }
        var one = cache.GetOrFetchAsync(29.21, 79.51, Fetch);
        var two = cache.GetOrFetchAsync(29.21, 79.51, Fetch);
        gate.SetResult("Haldwani");
        Assert.Equal("Haldwani", await one);
        Assert.Equal("Haldwani", await two);
        Assert.Equal(1, fetches);
    }

    [Fact]
    public async Task Redis_down_warms_nothing_and_lookups_still_fetch()
    {
        var redis = new CountingKvRedis { Down = true };
        var cache = new CityResolveCache(new MemoryCache(new MemoryCacheOptions()), redis.Connection);
        await cache.WarmManyAsync([(29.21, 79.51)]);
        var fetched = await cache.GetOrFetchAsync(29.21, 79.51, (_, _) => Task.FromResult<string?>("Haldwani"));
        Assert.Equal("Haldwani", fetched);
    }

    [Fact]
    public void Filter_warms_all_cells_before_the_per_cell_loop()
    {
        var src = Src("RentNearBy.Infrastructure", "Services", "ParentCityResolver.cs");
        Assert.True(src.IndexOf("await cache.WarmManyAsync(cells.Values);", StringComparison.Ordinal)
            < src.IndexOf("await Task.WhenAll(cells.Select(", StringComparison.Ordinal));
    }

    // ---------- F-29: split queries on the taxi detail loads ----------

    [Fact]
    public void Taxi_detail_loads_are_split_queries()
    {
        var src = Src("RentNearBy.Infrastructure", "Repositories", "TaxiListingRepository.cs");
        foreach (var method in new[] { "GetLiveByUserAsync(", "GetByIdWithAllAsync(", "GetBySlugWithAllAsync(", "GetByIdForAdminAsync(" })
        {
            var start = src.IndexOf("public async Task<TaxiListing?> " + method, StringComparison.Ordinal);
            Assert.True(start >= 0, method);
            var end = src.IndexOf(";", start, StringComparison.Ordinal);
            Assert.Contains(".AsSplitQuery()", src[start..end]);
        }
    }
}

// Needs RENTNEARBY_TEST_DB (PostGIS). Written, not run where the variable is unset.
public class PerfLaneCIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task A_taxi_just_inside_a_corner_of_the_old_box_is_still_returned()
    {
        const double lat = 29.2183, lng = 79.5130, km = 2;
        const double R = 6371.0;
        var dLat = km / R * (180.0 / Math.PI) * 0.999;
        var dLng = km / (R * Math.Cos(lat * Math.PI / 180.0)) * (180.0 / Math.PI) * 0.999;
        Guid id;
        await using (var c = CreateContext())
        {
            id = (await OwnerSeed.TaxiDriverAsync(c)).ListingId;
            await c.TaxiListings.Where(t => t.Id == id).ExecuteUpdateAsync(x => x
                .SetProperty(t => t.Latitude, (decimal)(lat + dLat)).SetProperty(t => t.Longitude, (decimal)(lng + dLng)));
        }
        await using var read = CreateContext();
        var rows = await new TaxiListingRepository(read).BrowseLocalNearAsync(lat, lng, km, false, 500);
        Assert.Contains(id, rows.Select(r => r.Item.Id));
    }

    [IntegrationFact]
    public async Task Near_browse_plan_uses_the_location_gist_index()
    {
        await using var c = CreateContext();
        var plan = string.Join('\n', await c.Database.SqlQueryRaw<string>("""
            EXPLAIN SELECT t."Id" FROM "TaxiListings" t
            WHERE ST_DWithin(t."Location", ST_SetSRID(ST_MakePoint(79.513, 29.2183), 4326)::geography, 2828)
            """).ToListAsync());
        Assert.Contains("ix_taxilistings_location_gist", plan);
    }

    [IntegrationFact]
    public async Task Journey_segment_rows_are_the_two_day_rows_of_the_journey_only()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync();
        var trip = await h.AddPlanAsync(seeker);
        var journey = Guid.NewGuid();
        var ctxJson = $"{{\"journeyId\":\"{journey}\"}}";
        await using (var c = CreateContext())
        {
            TripEnquiry Row(short? day) => new()
            {
                Id = Guid.NewGuid(), TripId = trip, TravellerUserId = seeker, OwnerUserId = Guid.NewGuid(), Kind = TripEnquiryKinds.Taxi,
                ListingId = Guid.NewGuid(), ListingName = "Hill Taxi", Day = day, ContextJson = ctxJson,
                Status = TripEnquiryStatuses.Asked, ExpiresAt = DateTime.UtcNow.AddDays(1),
            };
            c.TripEnquiries.AddRange(Row(1), Row(2), Row(null));
            await c.SaveChangesAsync();
        }
        await using var read = CreateContext();
        var rows = await new SavedJourneyRepository(read).GetSegmentRowsAsync(journey);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.NotNull(r.Day));
    }
}
