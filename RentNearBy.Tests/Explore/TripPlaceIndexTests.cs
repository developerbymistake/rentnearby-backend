using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Explore;

// GET /trips/places/index (PLAN.md 2.4): [name, cityKey, category, spotId] rows of every state pack, columns found by name, one
// build per pack tag, never a partial index, ETag = pack tag + row format, 304, 10 reads a minute, 503 while the packs are unknown.
public class TripPlaceIndexTests
{
    private static readonly Guid StateA = Guid.Parse("0b6e1f2a-3c4d-4e5f-8a9b-0c1d2e3f4a5b");
    private static readonly Guid StateB = Guid.Parse("1c7f2a3b-4d5e-4f60-9bac-1d2e3f4a5b6c");

    private sealed class Packs : ITripMapPackService
    {
        public bool Known { get; set; } = true;
        public Dictionary<Guid, (string Version, string? Json)> States { get; } = [];
        public int PackReads { get; private set; }

        public void Set(Guid state, string version, string? json) => States[state] = (version, json);

        public IReadOnlyList<TripMapPackInfo> List
            => States.Select(s => new TripMapPackInfo { StateId = s.Key, Version = s.Value.Version, Count = 1 }).ToList();

        public Task<IReadOnlyList<TripMapPackInfo>> ListAsync(CancellationToken ct = default) => Task.FromResult(List);

        public Task<(TripMapPackBytes? Pack, bool Unavailable)> GetAsync(Guid stateId, string version, CancellationToken ct = default)
        {
            PackReads++;
            var json = States[stateId].Json;
            return Task.FromResult<(TripMapPackBytes?, bool)>(json is null
                ? (null, true)
                : (new TripMapPackBytes(version, TripMapPackService.Gzip(Encoding.UTF8.GetBytes(json))), false));
        }

        public void Invalidate()
        {
        }

        public bool PacksKnown => Known;
    }

    // Columns in another order than Atlas sends them: they are read by name.
    private const string PackA = """{"cats":["temple","lake"],"fields":["id","name","cat","cityKey"],"s":[["a1","Naina Devi",0,210000001],["a2","Bhimtal Lake",1,210000002],["a3","",0,210000001],["a4","No City",0,0],["a5","Odd Category",9,210000001]]}""";
    private const string PackB = """{"cats":["cave"],"fields":["id","lat","lon","cat","rank","name","cityKey","thumb","nPhotos","vm"],"s":[["b1",1.0,2.0,0,1,"Bat Cave",210000009,null,0,60]]}""";

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static TripPlaceIndexService Service(Packs packs, TimeProvider? clock = null)
        => new(packs, NullLogger<TripPlaceIndexService>.Instance, clock);

    private static List<string> Rows(byte[] gzip, out string version)
    {
        using var doc = JsonDocument.Parse(TripMapPackService.Gunzip(gzip));
        version = doc.RootElement.GetProperty("version").GetString()!;
        return doc.RootElement.GetProperty("spots").EnumerateArray()
            .Select(r => $"{r[0].GetString()}|{r[1].GetInt64()}|{r[2].GetString()}").ToList();
    }

    // The 4th element is the spot id a plan is made on; the first three stay where old apps read them.
    [Fact]
    public async Task Each_row_ends_with_the_spot_id()
    {
        var packs = new Packs();
        packs.Set(StateA, "v1", PackA);
        packs.Set(StateB, "v1", PackB);
        var built = await Service(packs).GetAsync("t1", packs.List);

        using var doc = JsonDocument.Parse(TripMapPackService.Gunzip(built!.Gzip));
        var ids = doc.RootElement.GetProperty("spots").EnumerateArray().ToDictionary(r => r[0].GetString()!, r => r[3].GetString());
        Assert.Equal("a1", ids["Naina Devi"]);
        Assert.Equal("b1", ids["Bat Cave"]);
    }

    [Fact]
    public async Task Every_pack_gives_name_city_and_category_and_bad_rows_are_left_out()
    {
        var packs = new Packs();
        packs.Set(StateA, "v1", PackA);
        packs.Set(StateB, "v1", PackB);
        var built = await Service(packs).GetAsync("t1", packs.List);

        var rows = Rows(built!.Gzip, out var version);
        Assert.Equal("t1", version);
        Assert.Equal("t1", built.Version);
        Assert.Equal(
            ["Naina Devi|210000001|temple", "Bhimtal Lake|210000002|lake", "Odd Category|210000001|", "Bat Cave|210000009|cave"],
            rows);
    }

    [Fact]
    public async Task One_build_per_tag()
    {
        var packs = new Packs();
        packs.Set(StateA, "v1", PackA);
        var service = Service(packs);
        var first = await service.GetAsync("t1", packs.List);
        Assert.Same(first, await service.GetAsync("t1", packs.List));
        Assert.Equal(1, packs.PackReads);
    }

    [Fact]
    public async Task A_missing_pack_serves_the_previous_build_and_keeps_nothing_partial()
    {
        var packs = new Packs();
        packs.Set(StateA, "v1", PackA);
        packs.Set(StateB, "v1", null);
        var clock = new Clock();
        var service = Service(packs, clock);
        Assert.Null(await service.GetAsync("t1", packs.List));

        packs.Set(StateB, "v1", PackB);
        clock.Advance(TripPlaceIndexService.RetryAfter);
        var good = await service.GetAsync("t1", packs.List);
        Assert.NotNull(good);

        packs.Set(StateB, "v2", null);
        var stale = await service.GetAsync("t2", packs.List);
        Assert.Same(good, stale);
        Assert.Equal("t1", stale!.Version);

        packs.Set(StateB, "v2", PackB);
        clock.Advance(TripPlaceIndexService.RetryAfter);
        Assert.Equal("t2", (await service.GetAsync("t2", packs.List))!.Version);
    }

    [Fact]
    public async Task A_failed_build_is_not_repeated_for_every_request_until_the_wait_is_over_or_the_tag_changes()
    {
        var packs = new Packs();
        packs.Set(StateA, "v1", null);
        var clock = new Clock();
        var service = Service(packs, clock);

        Assert.Null(await service.GetAsync("t1", packs.List));
        for (var i = 0; i < 5; i++) Assert.Null(await service.GetAsync("t1", packs.List));
        clock.Advance(TripPlaceIndexService.RetryAfter - TimeSpan.FromSeconds(1));
        Assert.Null(await service.GetAsync("t1", packs.List));
        Assert.Equal(1, packs.PackReads);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await service.GetAsync("t1", packs.List));
        Assert.Equal(2, packs.PackReads);

        // Another tag is built at once.
        packs.Set(StateA, "v2", PackA);
        Assert.Equal("t2", (await service.GetAsync("t2", packs.List))!.Version);
        Assert.Equal(3, packs.PackReads);
    }

    [Fact]
    public async Task A_pack_without_its_columns_is_a_failed_build_that_is_also_remembered()
    {
        var packs = new Packs();
        packs.Set(StateA, "v1", """{"cats":[],"fields":["id"],"s":[]}""");
        var service = Service(packs, new Clock());
        Assert.Null(await service.GetAsync("t1", packs.List));
        Assert.Null(await service.GetAsync("t1", packs.List));
        Assert.Equal(1, packs.PackReads);
    }

    [Fact]
    public async Task A_known_empty_pack_list_is_an_empty_index()
    {
        var built = await Service(new Packs()).GetAsync("0", []);
        Assert.Empty(Rows(built!.Gzip, out _));
    }

    // ------------------------------------------------------------------ route

    private static ClaimsPrincipal Caller(Guid me) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, me.ToString())], "test"));

    private static DefaultHttpContext Http(string? ifNoneMatch = null, bool gzip = true)
    {
        var http = new DefaultHttpContext();
        if (ifNoneMatch is not null) http.Request.Headers.IfNoneMatch = ifNoneMatch;
        if (gzip) http.Request.Headers.AcceptEncoding = "gzip";
        return http;
    }

    private static int Status(IResult r) => (r as IStatusCodeHttpResult)?.StatusCode ?? 200;

    [Fact]
    public async Task The_route_tags_the_body_with_the_pack_tag_and_answers_304()
    {
        var packs = new Packs();
        packs.Set(StateA, "v1", PackA);
        var service = Service(packs);
        var limiter = new InMemoryRateLimitService();
        var me = Guid.NewGuid();
        var tag = $"\"{TripHandlers.PacksTag(packs.List)}:{TripPlaceIndexHandlers.Format}\"";

        var first = Http();
        var ok = await TripPlaceIndexHandlers.Index(Caller(me), first, packs, service, limiter);
        Assert.Equal(200, Status(ok));
        Assert.Equal(tag, first.Response.Headers.ETag.ToString());
        Assert.Equal("gzip", first.Response.Headers.ContentEncoding.ToString());

        var held = await TripPlaceIndexHandlers.Index(Caller(me), Http(tag), packs, service, limiter);
        Assert.Equal(304, Status(held));
        var weak = await TripPlaceIndexHandlers.Index(Caller(me), Http("W/" + tag), packs, service, limiter);
        Assert.Equal(304, Status(weak));

        var plain = Http(gzip: false);
        Assert.Equal(200, Status(await TripPlaceIndexHandlers.Index(Caller(me), plain, packs, service, limiter)));
        Assert.Equal(string.Empty, plain.Response.Headers.ContentEncoding.ToString());
    }

    [Fact]
    public async Task Unknown_packs_are_503_and_the_eleventh_read_of_a_minute_is_429()
    {
        var packs = new Packs { Known = false };
        var service = Service(packs);
        var limiter = new InMemoryRateLimitService();
        var me = Guid.NewGuid();
        for (var i = 0; i < TripPlaceIndexHandlers.MaxPerWindow; i++)
            Assert.Equal(503, Status(await TripPlaceIndexHandlers.Index(Caller(me), Http(), packs, service, limiter)));

        var http = Http();
        Assert.Equal(429, Status(await TripPlaceIndexHandlers.Index(Caller(me), http, packs, service, limiter)));
        Assert.NotEqual(string.Empty, http.Response.Headers["Retry-After"].ToString());
        Assert.Equal(0, packs.PackReads);
    }

    [Fact]
    public async Task No_caller_is_401()
    {
        var packs = new Packs();
        var r = await TripPlaceIndexHandlers.Index(new ClaimsPrincipal(new ClaimsIdentity()), Http(), packs, Service(packs),
            new InMemoryRateLimitService());
        Assert.Equal(401, Status(r));
    }
}
