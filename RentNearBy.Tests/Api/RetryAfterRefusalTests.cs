using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Middleware;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings.Invite;

namespace RentNearBy.Tests.Api;

public class RetryAfterRefusalTests
{
    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0.2, 1)]
    [InlineData(59.1, 60)]
    [InlineData(3600, 3600)]
    [InlineData(31536000, 31536000)]
    public void Seconds_round_up_and_are_never_zero(double wait, int expected)
        => Assert.Equal(expected, RateLimitRetry.Seconds(TimeSpan.FromSeconds(wait)));

    [Fact]
    public void A_limiter_refusal_names_only_a_known_wait()
    {
        Assert.Null(RateLimitRetry.Data(null, TimeSpan.FromHours(24)));

        var hourly = Json(RateLimitRetry.Data(TimeSpan.FromMinutes(25), TimeSpan.FromHours(1)));
        Assert.Equal(1500, hourly.GetProperty("retryAfterSeconds").GetInt32());
        Assert.False(hourly.TryGetProperty("scope", out _));

        var daily = Json(RateLimitRetry.Data(TimeSpan.FromHours(2), TimeSpan.FromHours(24)));
        Assert.Equal("daily", daily.GetProperty("scope").GetString());
        Assert.Equal(7200, daily.GetProperty("retryAfterSeconds").GetInt32());
    }

    [Fact]
    public void A_named_wait_becomes_the_retry_after_header()
    {
        var http = new DefaultHttpContext();
        SocialHttp.StampWait(http, null);
        Assert.Empty(http.Items);
        SocialHttp.StampWait(http, new { open = 3 });
        Assert.False(http.Response.Headers.ContainsKey("Retry-After"));
        Assert.True(http.Items.ContainsKey(LockTimeoutMiddleware.NoDefaultRetryKey));

        SocialHttp.StampWait(http, new { retryAfterSeconds = 90 });
        Assert.Equal("90", http.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public void A_limiter_wait_is_stamped_and_an_unknown_one_is_never_invented()
    {
        var known = new DefaultHttpContext();
        LockTimeoutMiddleware.StampRetryAfter(known, TimeSpan.FromSeconds(59.1));
        Assert.Equal("60", known.Response.Headers.RetryAfter.ToString());

        var unknown = new DefaultHttpContext();
        unknown.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        LockTimeoutMiddleware.StampRetryAfter(unknown, null);
        LockTimeoutMiddleware.DefaultRetryAfter(unknown.Response);
        Assert.False(unknown.Response.Headers.ContainsKey("Retry-After"));
    }

    [Fact]
    public void The_plain_429_repeats_the_header_wait_in_data()
    {
        var http = new DefaultHttpContext();
        Assert.Null(DataOf(ApiResults.TooManyRequestsResponse(http)));
        Assert.Null(DataOf(ApiResults.TooManyRequestsResponse()));

        http.Response.Headers["Retry-After"] = "120";
        Assert.Equal(120, Json(DataOf(ApiResults.TooManyRequestsResponse(http))).GetProperty("retryAfterSeconds").GetInt32());

        static object? DataOf(IResult result) => ((ApiResponse<object>)((IValueHttpResult)result).Value!).Data;
    }

    [Theory]
    [InlineData(OutingStates.Active, false, "locked")]
    [InlineData(OutingStates.Active, true, "readOnly")]
    [InlineData(OutingStates.Completed, false, "ended")]
    [InlineData(OutingStates.Deleted, true, "ended")]
    public void Invite_link_rotate_names_why_it_is_refused(string state, bool hidden, string expected)
        => Assert.Equal(expected, OutingInviteLinkService.RotateRefusalState(state, hidden ? DateTime.UtcNow : null));
}
