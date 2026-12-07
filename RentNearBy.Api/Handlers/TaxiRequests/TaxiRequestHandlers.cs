using System.Security.Claims;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.TaxiRequests;

// Traveller side of the taxi request system (contract section 5, T1 to T10). Every handler checks that the caller owns the
// trip or the request before it validates a body or calls a service; the services re-check inside their own transactions.
public static class TaxiRequestHandlers
{
    public static async Task<IResult?> CheckTripOwnerAsync(ApplicationDbContext db, Guid tripId, Guid userId, CancellationToken ct)
    {
        var owners = await db.Trips.AsNoTracking().Where(t => t.Id == tripId && t.State != OutingStates.Deleted)
            .Select(t => t.OwnerUserId).Take(1).ToListAsync(ct);
        if (owners.Count == 0) return ErrorResponse(404, "Trip not found", SocialErrorTypes.TripNotFound);
        // Outing access matrix: only the owner reaches the taxi routes of a trip; anyone else reads the one 404 shape.
        return owners[0] == userId ? null : ErrorResponse(404, "Trip not found", SocialErrorTypes.TripNotFound);
    }

    // The owner check of the taxi create (one statement), then the bike ride refusal: a ride never has a taxi.
    public static async Task<IResult?> CheckTaxiTripAsync(ApplicationDbContext db, Guid tripId, Guid userId, CancellationToken ct)
    {
        var rows = await db.Trips.AsNoTracking().Where(t => t.Id == tripId && t.State != OutingStates.Deleted)
            .Select(t => new { t.OwnerUserId, t.Kind }).Take(1).ToListAsync(ct);
        if (rows.Count == 0 || rows[0].OwnerUserId != userId) return ErrorResponse(404, "Trip not found", SocialErrorTypes.TripNotFound);
        return TaxiRequestCreateRules.RideRefusal(rows[0].Kind) is { } ride ? Refusal(ride) : null;
    }

    private static IResult Refusal(TaxiRequestError e, TimeSpan? retryAfter = null, HttpContext? http = null)
    {
        if (retryAfter is { } wait && http is not null)
            http.Response.Headers["Retry-After"] = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
        var data = (object?)e.Data;
        if (data is null && retryAfter is { } left) data = new { retryAfterSeconds = RentNearBy.Core.Models.RateLimitRetry.Seconds(left) };
        return ErrorResponse(e.Status, e.Message, e.Type, data);
    }

    // Validation errors carry the contract error type in the FluentValidation error code; any other rule is a plain BadRequest.
    public static async Task<IResult?> ValidateAsync<T>(IValidator<T> validator, T body)
    {
        var result = await validator.ValidateAsync(body);
        if (result.IsValid) return null;
        var first = result.Errors[0];
        var type = TaxiRequestErrorTypes.All.Contains(first.ErrorCode) || SocialErrorTypes.Contract.ContainsKey(first.ErrorCode)
            ? first.ErrorCode
            : TaxiRequestCreateRules.BadRequestType;
        return BadRequestResponse(first.ErrorMessage, type);
    }

    // The statuses of the contract error table for a TaxiActionResult error (the service names only the type).
    public static int StatusOf(string errorType) => errorType switch
    {
        TaxiRequestErrorTypes.NotTripOwner or TaxiRequestErrorTypes.NotOfferDriver => 403,
        TaxiRequestErrorTypes.TaxiRequestNotFound or TaxiRequestErrorTypes.OfferNotFound => 404,
        _ => 409,
    };

    public static IResult ActionRefusal(TaxiActionResult result)
    {
        var type = result.Error!;
        return ErrorResponse(StatusOf(type), TaxiRequestErrorTypes.Messages.GetValueOrDefault(type) ?? type, type, result.Data);
    }

    private static async Task<IResult> RespondAsync(TaxiRequestResult result, TaxiRequestViews views, HttpContext http, CancellationToken ct)
    {
        if (!result.IsOk) return Refusal(result.Error!, result.RetryAfter, http);
        var dto = await views.BuildAsync(result.Request!, ct);
        return result.Created ? CreatedResponse(dto, $"/api/v1/taxi-requests/{dto.Id}") : OkResponse(dto);
    }

    // T1 (07 section 3.2). A rough plan answers 409 TripDatesRequired; the app opens the travel details screen once.
    public static async Task<IResult> PickupPlaces(
        Guid tripId, ClaimsPrincipal principal, ApplicationDbContext db, TaxiPickupPlaces places, IOutingPlacesReader outingPlaces,
        ITripExecutionFeatureReader gate, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await CheckTripOwnerAsync(db, tripId, userId, ct) is { } denied) return denied;

        var trip = await db.Trips.AsNoTracking().FirstAsync(t => t.Id == tripId, ct);
        if (TaxiRequestCreateRules.RideRefusal(trip.Kind) is { } ride) return Refusal(ride);
        var isEvent = trip.Kind == OutingKinds.Event;
        if (!isEvent && (trip.DateMode != OutingDateModes.Exact || trip.StartDate is null || trip.EndDate is null))
            return Refusal(TaxiRequestCreateRules.DatesRequired(trip.WindowMonths));
        var lists = await places.GetAsync(trip.CityKey, trip.CityKey, ct);
        var placesCount = isEvent ? 0 : (await outingPlaces.ReadAsync(tripId, ct)).All.Count;
        var travellers = TaxiRequestCreateRules.TravellersOf(trip.Adults, trip.Children, trip.MemberCount + 1);
        return OkResponse(TaxiPickupPlaces.ToDto(lists, trip, await gate.IsEnabledAsync(), travellers, placesCount));
    }

    // T2
    public static async Task<IResult> Create(
        Guid tripId, CreateTaxiRequestDto body, IValidator<CreateTaxiRequestDto> validator, ClaimsPrincipal principal,
        ApplicationDbContext db, TaxiRequestService service, TaxiRequestViews views, HttpContext http, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await CheckTaxiTripAsync(db, tripId, userId, ct) is { } denied) return denied;
        if (await ValidateAsync(validator, body) is { } invalid) return invalid;
        return await RespondAsync(await service.CreateAsync(tripId, userId, body, ct), views, http, ct);
    }

    // T3
    public static async Task<IResult> GetForTrip(
        Guid tripId, ClaimsPrincipal principal, ApplicationDbContext db, TaxiRequestViews views, HttpContext http, IRateLimitService limiter,
        CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await TaxiRateLimits.ReadAsync(limiter, http, userId) is { } limited) return limited;
        if (await CheckTripOwnerAsync(db, tripId, userId, ct) is { } denied) return denied;
        var request = await views.CurrentForTripAsync(tripId, ct);
        return OkResponse(request is null ? null : await views.BuildAsync(request, ct));
    }

    // T4
    public static async Task<IResult> Get(
        Guid requestId, ClaimsPrincipal principal, TaxiRequestService service, TaxiRequestViews views, HttpContext http, IRateLimitService limiter,
        CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await TaxiRateLimits.ReadAsync(limiter, http, userId) is { } limited) return limited;
        return await RespondAsync(await service.OwnedAsync(requestId, userId, ct), views, http, ct);
    }

    // T5
    public static async Task<IResult> Cancel(
        Guid requestId, CancelTaxiRequestDto body, IValidator<CancelTaxiRequestDto> validator, ClaimsPrincipal principal,
        TaxiRequestService service, TaxiRequestViews views, HttpContext http, IRateLimitService limiter, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        return await TaxiRateLimits.ActionAsync(limiter, http, userId, async () =>
        {
            if (await service.OwnedAsync(requestId, userId, ct) is { IsOk: false } denied) return Refusal(denied.Error!);
            if (await ValidateAsync(validator, body) is { } invalid) return invalid;
            return await RespondAsync(await service.CancelAsync(requestId, userId, body.Reason, body.Chip, ct), views, http, ct);
        });
    }

    // T6
    public static async Task<IResult> AskMore(
        Guid requestId, ClaimsPrincipal principal, TaxiRequestService service, TaxiRequestViews views, HttpContext http, IRateLimitService limiter,
        CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        return await TaxiRateLimits.ActionAsync(limiter, http, userId, async () =>
        {
            if (await service.OwnedAsync(requestId, userId, ct) is { IsOk: false } denied) return Refusal(denied.Error!);
            return await RespondAsync(await service.AskMoreAsync(requestId, userId, ct), views, http, ct);
        });
    }

    // T7
    public static async Task<IResult> Select(
        Guid requestId, Guid offerId, ClaimsPrincipal principal, TaxiRequestService service, TaxiRequestViews views, HttpContext http,
        IRateLimitService limiter, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        return await TaxiRateLimits.ActionAsync(limiter, http, userId, async () =>
        {
            if (await service.OwnedAsync(requestId, userId, ct) is { IsOk: false } denied) return Refusal(denied.Error!);
            return await RespondAsync(await service.SelectAsync(requestId, offerId, userId, ct), views, http, ct);
        });
    }

    // T8
    public static async Task<IResult> NotAgreed(
        Guid requestId, Guid offerId, ClaimsPrincipal principal, TaxiRequestService service, TaxiRequestViews views, HttpContext http,
        IRateLimitService limiter, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        return await TaxiRateLimits.ActionAsync(limiter, http, userId, async () =>
        {
            if (await service.OwnedAsync(requestId, userId, ct) is { IsOk: false } denied) return Refusal(denied.Error!);
            return await RespondAsync(await service.NotAgreedAsync(requestId, offerId, userId, ct), views, http, ct);
        });
    }

    // T9
    public static async Task<IResult> End(
        Guid requestId, ClaimsPrincipal principal, TaxiRequestService service, TaxiBookingService bookings, TaxiRequestViews views,
        HttpContext http, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await service.OwnedAsync(requestId, userId, ct) is { IsOk: false } denied) return Refusal(denied.Error!);
        var ended = await bookings.EndByTravellerAsync(requestId, userId, ct);
        if (!ended.Ok) return ActionRefusal(ended);
        return await RespondAsync(await service.OwnedAsync(requestId, userId, ct), views, http, ct);
    }

    // T10
    public static async Task<IResult> Rate(
        Guid requestId, RateTaxiRequestDto body, IValidator<RateTaxiRequestDto> validator, ClaimsPrincipal principal,
        TaxiRequestService service, TaxiBookingService bookings, TaxiRequestViews views, HttpContext http, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await service.OwnedAsync(requestId, userId, ct) is { IsOk: false } denied) return Refusal(denied.Error!);
        if (await ValidateAsync(validator, body) is { } invalid) return invalid;
        var rated = await bookings.RateAsync(requestId, userId, body.Stars, ct);
        if (!rated.Ok) return ActionRefusal(rated);
        return await RespondAsync(await service.OwnedAsync(requestId, userId, ct), views, http, ct);
    }
}
