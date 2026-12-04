using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;
using static RentNearBy.Tests.Explore.ExploreKit;

namespace RentNearBy.Tests.Explore;

// The three handlers: caller, the feed read counter, weak ETag over the body (304), error mapping, limit bounds.
public class TripExploreHandlersTests
{
    private sealed class Limiter(bool allow) : IReadLimiter
    {
        public List<string> Keys { get; } = [];

        public Task<RateLimitResult> HitAsync(string windowKey, int max, TimeSpan window)
        {
            Keys.Add(windowKey);
            return Task.FromResult(new RateLimitResult(allow, allow ? max - 1 : 0, allow ? null : TimeSpan.FromSeconds(20)));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static DefaultHttpContext Http(Limiter limiter, string? ifNoneMatch = null)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IReadLimiter>(limiter).BuildServiceProvider(),
        };
        if (ifNoneMatch is not null) http.Request.Headers.IfNoneMatch = ifNoneMatch;
        return http;
    }

    private static ClaimsPrincipal Caller(Guid me) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, me.ToString())], "test"));

    private static int Status(IResult r) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(r).StatusCode ?? 200;

    private static ExploreKit Kit()
    {
        var kit = new ExploreKit();
        kit.OwnDistrict = Guid.NewGuid();
        kit.Districts.ByCity[kit.EventCity!.Value] = Found(kit.OwnDistrict.Value, "Nainital", kit.EventCity);
        var id = Guid.NewGuid();
        kit.Feed.Cards[id] = Card(id);
        kit.Feed.Rails[FeedSorts.Start].Add(id);
        kit.Counts.Top = [City(210000001, "Almora", 3)];
        return kit;
    }

    [Fact]
    public async Task Home_sends_a_weak_etag_and_answers_304_when_the_client_holds_it()
    {
        var kit = Kit();
        var first = Http(new Limiter(true));
        var ok = await TripExploreHandlers.Home(Caller(kit.Me), first, kit.Reader(), TimeProvider.System, default);
        Assert.Equal(200, Status(ok));
        var etag = first.Response.Headers.ETag.ToString();
        Assert.StartsWith("W/\"", etag);
        Assert.Equal("private, no-cache", first.Response.Headers.CacheControl.ToString());

        var again = await TripExploreHandlers.Home(Caller(kit.Me), Http(new Limiter(true), etag), kit.Reader(), TimeProvider.System, default);
        Assert.Equal(304, Status(again));
    }

    [Fact]
    public async Task A_changed_body_changes_the_etag()
    {
        var kit = Kit();
        var first = Http(new Limiter(true));
        await TripExploreHandlers.Home(Caller(kit.Me), first, kit.Reader(), TimeProvider.System, default);
        var etag = first.Response.Headers.ETag.ToString();

        kit.Counts.Own = new() { [210000001] = 1 };
        var second = await TripExploreHandlers.Home(Caller(kit.Me), Http(new Limiter(true), etag), kit.Reader(), TimeProvider.System, default);
        Assert.Equal(200, Status(second));
    }

    [Fact]
    public async Task Destinations_etag_is_computed_after_the_own_plans_subtraction()
    {
        var kit = Kit();
        var first = Http(new Limiter(true));
        await TripExploreHandlers.Destinations(Caller(kit.Me), first, kit.Reader(), TimeProvider.System, default);
        var etag = first.Response.Headers.ETag.ToString();

        var same = await TripExploreHandlers.Destinations(Caller(kit.Me), Http(new Limiter(true), etag), kit.Reader(), TimeProvider.System, default);
        Assert.Equal(304, Status(same));

        kit.Counts.Own = new() { [210000001] = 1 };
        var changed = await TripExploreHandlers.Destinations(Caller(kit.Me), Http(new Limiter(true), etag), kit.Reader(), TimeProvider.System, default);
        Assert.Equal(200, Status(changed));
        var body = Assert.IsType<Ok<ApiResponse<DestinationsDto>>>(changed).Value!.Data!;
        Assert.Equal(2, body.Items[0].ActivePlans);
    }

    [Fact]
    public async Task Happening_answers_304_on_a_held_etag()
    {
        var kit = Kit();
        var first = Http(new Limiter(true));
        Assert.Equal(200, Status(await TripExploreHandlers.Happening(Caller(kit.Me), first, kit.Reader(), TimeProvider.System, default)));
        var etag = first.Response.Headers.ETag.ToString();
        Assert.Equal(304, Status(await TripExploreHandlers.Happening(Caller(kit.Me), Http(new Limiter(true), etag), kit.Reader(), TimeProvider.System, default)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(OutingLimits.DestinationsMax + 1)]
    public async Task Destinations_limit_outside_1_to_50_is_invalid_plan_limit(int limit)
    {
        var kit = Kit();
        var limiter = new Limiter(true);
        var r = await TripExploreHandlers.Destinations(Caller(kit.Me), Http(limiter), kit.Reader(), TimeProvider.System, default, limit);
        Assert.Equal(400, Status(r));
        Assert.Empty(limiter.Keys);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(OutingLimits.DestinationsMax)]
    public async Task Destinations_limit_bounds_are_accepted(int limit)
    {
        var kit = Kit();
        var r = await TripExploreHandlers.Destinations(Caller(kit.Me), Http(new Limiter(true)), kit.Reader(), TimeProvider.System, default, limit);
        Assert.Equal(200, Status(r));
    }

    [Fact]
    public async Task A_destinations_cursor_that_is_not_its_own_is_400_before_anything_is_read()
    {
        var kit = Kit();
        var limiter = new Limiter(true);
        var r = await TripExploreHandlers.Destinations(Caller(kit.Me), Http(limiter), kit.Reader(), TimeProvider.System, default, null, "garbage");
        Assert.Equal(400, Status(r));
        Assert.Empty(limiter.Keys);
        Assert.Equal(0, kit.Statements);
    }

    [Fact]
    public async Task Happening_city_key_below_one_is_invalid_plan()
    {
        var kit = Kit();
        var r = await TripExploreHandlers.Happening(Caller(kit.Me), Http(new Limiter(true)), kit.Reader(), TimeProvider.System, default, 0);
        Assert.Equal(400, Status(r));
    }

    [Fact]
    public async Task The_three_routes_share_the_feed_read_counter_and_answer_429_with_retry_after()
    {
        var kit = Kit();
        var limiter = new Limiter(false);
        var http = Http(limiter);
        var now = new DateTimeOffset(2026, 12, 2, 10, 30, 15, TimeSpan.Zero);
        var clock = new FixedClock(now);
        var r = await TripExploreHandlers.Home(Caller(kit.Me), http, kit.Reader(), clock, default);
        Assert.Equal(429, Status(r));
        Assert.Equal("20", http.Response.Headers["Retry-After"].ToString());
        await TripExploreHandlers.Destinations(Caller(kit.Me), Http(limiter), kit.Reader(), clock, default);
        await TripExploreHandlers.Happening(Caller(kit.Me), Http(limiter), kit.Reader(), clock, default);
        Assert.Equal(3, limiter.Keys.Count);
        Assert.All(limiter.Keys, k => Assert.Equal(OutingRateLimits.FeedWindowKey(kit.Me, now.UtcDateTime), k));
        Assert.Equal(0, kit.Statements);
    }

    [Fact]
    public async Task No_caller_is_401_and_a_missing_user_row_is_401()
    {
        var kit = Kit();
        var anon = await TripExploreHandlers.Home(new ClaimsPrincipal(new ClaimsIdentity()), Http(new Limiter(true)), kit.Reader(), TimeProvider.System, default);
        Assert.Equal(401, Status(anon));
        kit.NoUser = true;
        var gone = await TripExploreHandlers.Happening(Caller(kit.Me), Http(new Limiter(true)), kit.Reader(), TimeProvider.System, default);
        Assert.Equal(401, Status(gone));
    }

    [Fact]
    public async Task Errors_go_through_the_typed_error_shape()
    {
        var kit = Kit();
        kit.OwnDistrict = null;
        var r = await TripExploreHandlers.Happening(Caller(kit.Me), Http(new Limiter(true)), kit.Reader(), TimeProvider.System, default);
        Assert.Equal(409, Status(r));
        var json = Assert.IsType<JsonHttpResult<ApiResponse<object>>>(r).Value!;
        Assert.Equal("LocationRequired", json.Error!.Type);
    }
}
