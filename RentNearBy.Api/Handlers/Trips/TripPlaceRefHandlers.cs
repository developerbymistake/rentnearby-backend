using System.Security.Claims;
using FluentValidation;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// POST /trips/places/resolve {cityKey, spotId} | {cityKey, name, latitude, longitude} -> the signed placeRef of an event venue.
// A spot comes from the city spot cache (no network); a typed pick is verified by ONE Photon call, outside any transaction,
// and must resolve to the same city. The point is never logged.
public static class TripPlaceRefHandlers
{
    public static async Task<IResult> Resolve(
        ResolvePlaceRequest request, IValidator<ResolvePlaceRequest> validator, ClaimsPrincipal principal, HttpContext http,
        IRateLimitService limiter, ITripSpotCache spots, ICityResolver resolver, PhotonPlaceVerifier photon, OutingPlaceRef placeRefs,
        TimeProvider clock, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return OutingHttp.Invalid(validation);
        return await OutingHttp.WriteAsync(limiter, http, me, OutingRateLimits.PlaceResolve(me), async () =>
        {
            var place = request.SpotId is { } spotId
                ? await FromSpotAsync(request.CityKey, spotId, spots, ct)
                : await FromSearchAsync(request, resolver, photon, ct);
            if (place.Error is { } error)
                return SocialHttp.Error(error, place.Data ?? (error == SocialErrorTypes.InvalidPlan ? new { field = OutingFields.FieldPlaceRef } : null));
            var now = clock.GetUtcNow().UtcDateTime;
            var verified = place.Place!;
            return OkResponse(new PlaceRefDto
            {
                PlaceRef = placeRefs.Issue(verified, now),
                Name = verified.Name,
                Detail = verified.Detail,
                Latitude = verified.Latitude,
                Longitude = verified.Longitude,
                ExpiresAt = OutingPlaceRef.ExpiresAt(now),
            });
        });
    }

    public sealed record Resolved(VerifiedPlace? Place, string? Error, object? Data = null);

    public const string FieldName = "name";

    private static async Task<Resolved> FromSpotAsync(long cityKey, string spotId, ITripSpotCache spots, CancellationToken ct)
    {
        var cached = await spots.GetAsync(cityKey, ct);
        if (cached is null) return new Resolved(null, SocialErrorTypes.CityCatalogUnavailable);
        var spot = cached.Spots.Find(s => string.Equals(s.Id, spotId, StringComparison.Ordinal));
        if (spot is null) return new Resolved(null, SocialErrorTypes.InvalidPlan);
        var detail = string.IsNullOrWhiteSpace(spot.Area) ? cached.CityName : $"{spot.Area}, {cached.CityName}";
        return new Resolved(new VerifiedPlace(VerifiedPlace.SourceSpot, spot.Id, cityKey, spot.DisplayName ?? spot.Name, detail,
            spot.Latitude, spot.Longitude, default), null);
    }

    private static async Task<Resolved> FromSearchAsync(ResolvePlaceRequest r, ICityResolver resolver, PhotonPlaceVerifier photon, CancellationToken ct)
    {
        var lat = r.Latitude!.Value;
        var lng = r.Longitude!.Value;
        var pin = await resolver.ResolveAsync(lat, lng);
        var cityError = CityError(pin, r.CityKey);
        if (cityError is not null) return new Resolved(null, cityError);
        // The typed text goes through the one text pipeline like every other text: emoji and contact data are refused.
        var typed = PlainText.CleanStrict(r.Name);
        if (!typed.Ok) return new Resolved(null, SocialErrorTypes.TextNotAllowed, new { field = FieldName, reason = typed.Error });
        if (typed.Text.Length == 0) return new Resolved(null, SocialErrorTypes.InvalidPlan);
        var check = await photon.VerifyAsync(typed.Text, lat, lng, ct);
        if (check.Status == PhotonVerifyStatus.Unavailable) return new Resolved(null, SocialErrorTypes.PlaceSearchUnavailable);
        if (check.Status != PhotonVerifyStatus.Verified || VenueName(typed.Text, check.Name) is not { } name)
            return new Resolved(null, SocialErrorTypes.PlaceRefInvalid);
        return new Resolved(new VerifiedPlace(VerifiedPlace.SourceSearch, check.SourceId, r.CityKey, name,
            string.IsNullOrWhiteSpace(check.Detail) ? pin.City!.Name : check.Detail!, lat, lng, default), null);
    }

    // The stored name is Photon's own name. The cleaned typed text stands in only when that name is unusable and the fold
    // dropped nothing from it but spaces (the match vouched for every character); else null = refused.
    public static string? VenueName(string typed, string? sourceName)
    {
        var source = PlainText.CleanStrict(sourceName);
        if (source.Ok && source.Text.Length > 0) return source.Text;
        return typed.All(c => c == ' ' || SearchKeys.Fold(c.ToString()).Length > 0) ? typed : null;
    }

    // The pick must lie in the asked city (the event city).
    public static string? CityError(CityPin pin, long cityKey)
    {
        if (!pin.Available) return SocialErrorTypes.CityCatalogUnavailable;
        return pin.City?.CityKey == cityKey ? null : SocialErrorTypes.PlaceOutsideCity;
    }
}
