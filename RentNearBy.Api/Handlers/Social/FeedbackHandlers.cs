using System.Security.Claims;
using FluentValidation;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

// POST /social/feedback (frame P11). appVersion comes from the X-App-Version header.
public static class FeedbackHandlers
{
    public const string AppVersionHeader = "X-App-Version";
    public const int AdminPageMax = 50;

    public static async Task<IResult> Send(
        FeedbackRequest request, IValidator<FeedbackRequest> validator, ClaimsPrincipal principal, FeedbackService feedback,
        ApplicationDbContext db, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return SocialHttp.Invalid(validation);
        var version = http.Request.Headers[AppVersionHeader].ToString();
        // No route quota: the weekly rule is in SQL and its refusal names the date. The shared attempt permit stays.
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        if (await SocialSql.GuardAsync(db, me, false, ct) is { } fail) return SocialHttp.Error(fail.Type, fail.Data);
        var result = await feedback.SendAsync(me, request, version, ct);
        if (!result.Ok) SocialHttp.StampWait(http, result.ErrorData);
        return SocialHttp.From(result);
    }

}
