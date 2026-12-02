using System.Security.Claims;
using FluentValidation;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Handlers.Social;

// PUT /social/me/event-city (the point travels in the body only, never in a query string or a log) and PUT /social/me/plus-badge.
public static class EventCityHandlers
{
    public static async Task<IResult> SetEventCity(
        EventCityRequest request, IValidator<EventCityRequest> validator, ClaimsPrincipal principal, SocialProfileService profiles,
        ApplicationDbContext db, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldDevicePoint });
        return await SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.EventCity(ProfileHandlers.BuddyCaller(principal)), false,
            async me => SocialHttp.From(await profiles.SetEventCityAsync(me, request.Latitude, request.Longitude, ct)), ct);
    }

    public static Task<IResult> SetPlusBadge(
        PlusBadgeRequest request, ClaimsPrincipal principal, SocialProfileService profiles, ApplicationDbContext db,
        IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, SocialRateLimits.Write(ProfileHandlers.BuddyCaller(principal)), false,
            async me => SocialHttp.From(await profiles.SetPlusBadgeAsync(me, request.Show, ct)), ct);
}
