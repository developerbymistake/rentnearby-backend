using System.Security.Claims;
using System.Text.Json;
using FluentValidation;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// Shared parts of the outing core routes.
public static class OutingHttp
{
    public static IResult From<T>(OutingResult<T> result, string? createdAt = null)
    {
        if (!result.Ok) return SocialHttp.Error(result.ErrorType!, result.ErrorData);
        return result.Created && createdAt is not null ? CreatedResponse(result.Value!, createdAt) : OkResponse(result.Value!);
    }

    public static IResult Invalid(FluentValidation.Results.ValidationResult validation)
        => SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = validation.Errors.FirstOrDefault()?.ErrorCode ?? "body" });

    // A write that names no new person: attempt permit (kept), then the route quota (given back on a business refusal).
    public static async Task<IResult> WriteAsync(
        IRateLimitService limiter, HttpContext http, Guid me, BuddyRateLimit quota, Func<Task<IResult>> action)
    {
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        return await BuddyHttp.ActionLimitAsync(limiter, http, quota, action);
    }
}

// POST /trips, GET/PUT/DELETE /trips/{id}, GET /trips/mine, GET /trips/locked. Seeker only. Not visible = 404 TripNotFound.
public static class TripItemHandlers
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<IResult> Create(
        CreateTripRequest request, IValidator<CreateTripRequest> validator, ClaimsPrincipal principal, HttpContext http,
        IRateLimitService limiter, OutingService outings, IFaceFlags faceFlags, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return OutingHttp.Invalid(validation);
        // The attempt permit comes before any SQL: a caller over outing:try never costs the create head.
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;

        var head = await outings.HeadAsync(me, ct);
        if (head is null) return UnauthorizedResponse();
        // The photo check gate (FACE_GATE, default off), before the create quota: a 403 never gives a permit back, a refused tap must not spend one.
        if (head.HasProfile && await faceFlags.GateEnabledAsync() && await outings.FaceRefusalAsync(me, head, ct) is { } face)
            return SocialHttp.Error(face.Type, face.Data);
        return await SocialHttp.WriteWithIpAsync(limiter, http, me, head.AccountCreatedAt, OutingRateLimits.Create(me), OutingRateLimits.CreateIp,
            async () =>
            {
                var result = await outings.CreateAsync(me, head, request, ct);
                SocialHttp.StampWait(http, result.ErrorData);
                return OutingHttp.From(result, result.Value is { } page ? $"/api/v1/trips/{page.TripId}" : null);
            }, attemptTaken: true);
    }

    public static async Task<IResult> GetById(
        Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter, OutingReader reader, CancellationToken ct)
        => await SocialHttp.ReadAsync(principal, limiter, http, async me =>
        {
            var page = await reader.PageAsync(me, id, ct);
            if (page is null) return SocialHttp.Error(SocialErrorTypes.TripNotFound);
            var etag = OutingEtag.For(JsonSerializer.Serialize(page, Json));
            return OutingEtag.Apply(http, etag) ? Results.StatusCode(StatusCodes.Status304NotModified) : OkResponse(page);
        });

    public static async Task<IResult> Update(
        Guid id, UpdateTripRequest request, IValidator<UpdateTripRequest> validator, ClaimsPrincipal principal, HttpContext http,
        IRateLimitService limiter, OutingService outings, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return OutingHttp.Invalid(validation);
        return await OutingHttp.WriteAsync(limiter, http, me, OutingRateLimits.Write(me),
            async () => OutingHttp.From(await outings.UpdateAsync(me, id, request, ct)));
    }

    public static async Task<IResult> Delete(
        Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter, OutingService outings, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        return await OutingHttp.WriteAsync(limiter, http, me, OutingRateLimits.Write(me), async () =>
        {
            var result = await outings.DeleteAsync(me, id, ct);
            return result.Ok ? SocialHttp.Empty() : SocialHttp.Error(result.ErrorType!, result.ErrorData);
        });
    }

    // POST /trips/{id}/complete (mapped by the trip execution endpoint table onto TripLifecycleHandlers.Complete, which calls this).
    public static async Task<IResult> Complete(
        Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter, OutingService outings, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        return await OutingHttp.WriteAsync(limiter, http, me, OutingRateLimits.Write(me),
            async () => OutingHttp.From(await outings.CompleteAsync(me, id, ct)));
    }

    // GET /trips/mine?tab=mine|joined|past|requested&kind=plan|event&cursor&limit. Four keyset lists, never a union of tabs.
    public static async Task<IResult> Mine(
        ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter, OutingReader reader, CancellationToken ct,
        string? tab = null, string? kind = null, string? cursor = null, int? limit = null)
    {
        var t = string.IsNullOrEmpty(tab) ? OutingMineTabs.Mine : tab;
        if (!OutingMineTabs.All.Contains(t)) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = "tab" });
        if (!string.IsNullOrEmpty(kind) && OutingKinds.FromWire(kind) is null) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = "kind" });
        if (limit is < 1 or > OutingLimits.PageMax) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = "limit" });
        return await SocialHttp.ReadAsync(principal, limiter, http, async me =>
        {
            var page = await reader.MineAsync(me, t, kind, cursor, limit ?? OutingLimits.PageDefault, ct);
            if (page is null) return BuddyHttp.BadCursor();
            if (string.IsNullOrEmpty(cursor))
            {
                var etag = OutingEtag.For(me, t, kind, JsonSerializer.Serialize(page, Json));
                if (OutingEtag.Apply(http, etag)) return Results.StatusCode(StatusCodes.Status304NotModified);
            }
            return OkResponse(page);
        });
    }

    // GET /trips/locked (cap 50): the owner's locked plans and events with the free limits.
    public static async Task<IResult> Locked(
        ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter, OutingReader reader, CancellationToken ct)
        => await SocialHttp.ReadAsync(principal, limiter, http, async me => OkResponse(await reader.LockedAsync(me, ct)));
}
