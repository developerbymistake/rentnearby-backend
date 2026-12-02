using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Tests.Buddy.Foundation;

public class BuddyAbuseGuardTests
{
    private static readonly BuddyRateLimit Limit = new("buddy:test:action", 2, TimeSpan.FromMinutes(1));

    [Theory]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(400, true)]
    [InlineData(409, true)]
    [InlineData(422, true)]
    public void Forged_or_foreign_calls_keep_the_permit_business_refusals_give_it_back(int status, bool givesBack)
        => Assert.Equal(givesBack, BuddyHttp.GivesPermitBack(ErrorResponse(status, "x", "X")));

    [Fact]
    public void A_success_never_gives_the_permit_back()
        => Assert.False(BuddyHttp.GivesPermitBack(OkResponse(new { })));

    [Fact]
    public async Task Hammering_a_404_route_runs_into_the_limit()
    {
        var limiter = new InMemoryRateLimitService(() => 0);
        var http = new DefaultHttpContext();
        for (var i = 0; i < 2; i++)
            await BuddyHttp.ActionLimitAsync(limiter, http, Limit, () => Task.FromResult(ErrorResponse(404, "Trip not found", BuddyErrorTypes.TripNotFound)));
        var third = await BuddyHttp.ActionLimitAsync(limiter, http, Limit, () => Task.FromResult(OkResponse(new { })));
        Assert.Equal(429, Assert.IsAssignableFrom<IStatusCodeHttpResult>(third).StatusCode);
    }

    // Rewritten on the kept error table: the type form of the rule follows each type's status.
    [Fact]
    public void Error_types_follow_their_status()
    {
        Assert.False(BuddyHttp.GivesPermitBack(BuddyErrorTypes.TripNotFound));
        Assert.False(BuddyHttp.GivesPermitBack(BuddyErrorTypes.NotTripOwner));
        Assert.False(BuddyHttp.GivesPermitBack(RentNearBy.Core.Models.Friends.FriendErrorTypes.PersonNotFound));
        Assert.True(BuddyHttp.GivesPermitBack(BuddyErrorTypes.AlreadySharing));
    }

    [Fact]
    public async Task A_business_refusal_gives_the_permit_back()
    {
        var limiter = new InMemoryRateLimitService(() => 0);
        var http = new DefaultHttpContext();
        for (var i = 0; i < 5; i++)
            await BuddyHttp.ActionLimitAsync(limiter, http, Limit,
                () => Task.FromResult(ErrorResponse(BuddyErrorTypes.StatusOf(BuddyErrorTypes.AlreadySharing), "x", BuddyErrorTypes.AlreadySharing)));
        var next = await BuddyHttp.ActionLimitAsync(limiter, http, Limit, () => Task.FromResult(OkResponse(new { })));
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(next).StatusCode);
    }
}
