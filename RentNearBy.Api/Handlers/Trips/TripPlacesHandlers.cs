using System.Security.Claims;
using FluentValidation;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// GET /trips/{id}/places (owner and Joined members), PUT /trips/{id}/places (owner, plan only, max 60, version).
public static class TripPlacesHandlers
{
    public static async Task<IResult> Get(
        Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter, OutingPlacesService places, CancellationToken ct)
        => await SocialHttp.ReadAsync(principal, limiter, http, async me => OutingHttp.From(await places.GetAsync(me, id, ct)));

    public static async Task<IResult> Put(
        Guid id, PutPlacesRequest request, IValidator<PutPlacesRequest> validator, ClaimsPrincipal principal, HttpContext http,
        IRateLimitService limiter, OutingPlacesService places, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return OutingHttp.Invalid(validation);
        return await OutingHttp.WriteAsync(limiter, http, me, OutingRateLimits.Write(me),
            async () => OutingHttp.From(await places.PutAsync(me, id, request, ct)));
    }
}
