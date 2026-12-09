using System.Security.Claims;
using FluentValidation;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Edge;

// SEC-8: POST /trips takes the attempt permit before any SQL and charges it once.
public class CreateAttemptOrderTests
{
    private static readonly Guid Me = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task A_caller_over_the_attempt_limit_gets_429_before_the_create_head_runs()
    {
        var limiter = new RecordingLimiter();
        limiter.Deny.Add(OutingRateLimits.Attempt(Me).Key);
        var http = EdgeHttp.Context(limiter);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Me.ToString())], "test"));
        // No database: the head would throw if it ran.
        var outings = new OutingService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, NullLogger<OutingService>.Instance, null!);

        var result = await TripItemHandlers.Create(new CreateTripRequest(), new InlineValidator<CreateTripRequest>(), user, http, limiter,
            outings, new RentNearBy.Tests.FaceWorker.FakeFlags(), CancellationToken.None);

        Assert.Equal(429, EdgeHttp.Status(result));
        Assert.Empty(limiter.Taken);
    }

    [Fact]
    public void Create_takes_the_attempt_before_the_head_and_tells_the_wrapper_it_is_taken()
    {
        var text = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Api", "Handlers", "Trips", "TripItemHandlers.cs"));
        var start = text.IndexOf("public static async Task<IResult> Create(", StringComparison.Ordinal);
        var end = text.IndexOf("public static async Task<IResult> GetById(", StringComparison.Ordinal);
        var create = text[start..end];

        var attempt = create.IndexOf("SocialHttp.AttemptAsync(", StringComparison.Ordinal);
        Assert.True(attempt > 0);
        Assert.True(attempt < create.IndexOf("HeadAsync(", StringComparison.Ordinal));
        Assert.Contains("attemptTaken: true", create);
    }
}
