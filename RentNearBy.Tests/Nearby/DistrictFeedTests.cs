using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using RentNearBy.Tests.Taxis;

namespace RentNearBy.Tests.Nearby;

public class DistrictFeedHandlerTests
{
    private static readonly Guid DistrictId = Guid.NewGuid();

    private sealed class RecordingQuery : INearbyFeedQuery
    {
        public readonly List<NearbyFilter> Seen = [];

        public Task<IReadOnlyList<NearbyRow>> PageAsync(NearbyKind kind, double lat, double lng, NearbyToken? after, int take,
            NearbyFilter filter, CancellationToken ct = default) => Record(filter);

        public Task<IReadOnlyList<NearbyRow>> FeaturedAsync(NearbyKind kind, double lat, double lng, double maxKm, int take,
            NearbyFilter filter, CancellationToken ct = default) => Record(filter);

        private Task<IReadOnlyList<NearbyRow>> Record(NearbyFilter filter)
        {
            Seen.Add(filter);
            return Task.FromResult<IReadOnlyList<NearbyRow>>([]);
        }
    }

    private sealed class Limiter(bool allow) : IRateLimitService
    {
        public readonly List<string> Keys = [];

        public Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
        {
            Keys.Add(key);
            return Task.FromResult(new RateLimitResult(allow, 0, allow ? null : TimeSpan.FromSeconds(30)));
        }

        public Task ReleaseAsync(string key, string token) => Task.CompletedTask;
    }

    private static Task<IResult> Stays(RecordingQuery query, Guid? districtId, Limiter limiter, HttpContext http)
        => StayFeedHandlers.GetFeed(29.2, 79.5, 5, null, null, null, query, new FakeFeedContext(), null!, default, districtId, limiter, http);

    [Fact]
    public async Task Stay_feed_passes_the_district_to_the_page_and_featured_reads()
    {
        var query = new RecordingQuery();
        var limiter = new Limiter(true);

        var result = await Stays(query, DistrictId, limiter, new DefaultHttpContext());

        Assert.Equal(200, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(2, query.Seen.Count);
        Assert.All(query.Seen, f => Assert.Equal(DistrictId, f.DistrictId));
        Assert.StartsWith("stays:feed:district:", Assert.Single(limiter.Keys));
    }

    [Fact]
    public async Task Stay_feed_of_a_district_is_rate_limited_before_any_read()
    {
        var query = new RecordingQuery();
        var http = new DefaultHttpContext();

        var result = await Stays(query, DistrictId, new Limiter(false), http);

        Assert.Equal(429, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal("30", http.Response.Headers["Retry-After"].ToString());
        Assert.Empty(query.Seen);
    }

    [Fact]
    public async Task Stay_feed_without_a_district_is_unchanged()
    {
        var query = new RecordingQuery();
        var limiter = new Limiter(false);

        var result = await Stays(query, null, limiter, new DefaultHttpContext());

        Assert.Equal(200, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Empty(limiter.Keys);
        Assert.All(query.Seen, f => Assert.Null(f.DistrictId));
    }

    [Fact]
    public async Task Taxi_feed_passes_the_district_and_todays_day()
    {
        var query = new RecordingQuery();

        var result = await TaxiFeedHandlers.GetFeed(29.2, 79.5, 5, null, null, query, new FakeFeedContext(), null!, new Limiter(true),
            new ClaimsPrincipal(), new DefaultHttpContext(), default, districtId: DistrictId);

        Assert.Equal(200, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(2, query.Seen.Count);
        Assert.All(query.Seen, f =>
        {
            Assert.Equal(DistrictId, f.DistrictId);
            Assert.Equal(TaxiFeedHandlers.TodayIst(null), f.Day);
        });
    }

    [Theory]
    [InlineData(NearbyKind.Stay, "s.\"DistrictId\" = @district")]
    [InlineData(NearbyKind.Taxi, "t.\"DistrictId\" = @district")]
    public void District_is_a_parameter_of_the_page_sql(NearbyKind kind, string clause)
    {
        Assert.Contains(clause, NearbyFeedQuery.BuildPageSql(kind, false, new NearbyFilter(DistrictId: DistrictId)));
        Assert.DoesNotContain("@district", NearbyFeedQuery.BuildPageSql(kind, false, new NearbyFilter()));
    }
}

[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public class DistrictFeedQueryTests(TestDatabase db)
{
    private static District NewDistrict() => new()
    {
        Id = Guid.NewGuid(), Name = "Rail test " + Guid.NewGuid().ToString("N")[..6], StateName = "Test", IsActive = true,
        CreatedAt = DateTime.UtcNow,
    };

    [IntegrationFact]
    public async Task Only_the_district_comes_back_even_when_all_of_it_is_far_from_the_point()
    {
        District mine = NewDistrict(), other = NewDistrict();
        await using (var ctx = db.CreateContext())
        {
            ctx.Districts.AddRange(mine, other);
            await ctx.SaveChangesAsync();
        }
        try
        {
            await using var h = new JourneyHarness(db);
            async Task<Guid> Stay(Guid? district)
            {
                var id = await h.AddStayAsync(await h.AddStayOwnerAsync());
                await using var ctx = db.CreateContext();
                await ctx.StayListings.Where(s => s.Id == id).ExecuteUpdateAsync(x => x.SetProperty(s => s.DistrictId, district));
                return id;
            }
            async Task<Guid> Taxi(Guid? district)
            {
                var id = await h.AddTaxiAsync(await h.AddTaxiDriverAsync());
                await using var ctx = db.CreateContext();
                await ctx.TaxiListings.Where(t => t.Id == id).ExecuteUpdateAsync(x => x.SetProperty(t => t.DistrictId, district));
                return id;
            }

            var stay = await Stay(mine.Id);
            await Stay(other.Id);
            await Stay(null);
            var taxi = await Taxi(mine.Id);
            await Taxi(other.Id);
            await Taxi(null);

            await using var read = db.CreateContext();
            var query = new NearbyFeedQuery(read);
            var filter = new NearbyFilter(DistrictId: mine.Id);

            Assert.Equal(stay, Assert.Single(await query.PageAsync(NearbyKind.Stay, 18.5204, 73.8567, null, 6, filter)).Id);
            Assert.Equal(taxi, Assert.Single(await query.PageAsync(NearbyKind.Taxi, 18.5204, 73.8567, null, 6, filter)).Id);
        }
        finally
        {
            await using var ctx = db.CreateContext();
            await ctx.Districts.Where(d => d.Id == mine.Id || d.Id == other.Id).ExecuteDeleteAsync();
        }
    }
}
