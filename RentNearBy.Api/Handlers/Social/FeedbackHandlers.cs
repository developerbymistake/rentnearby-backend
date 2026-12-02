using System.Security.Claims;
using FluentValidation;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

// POST /social/feedback (frame P11) and the admin list GET /admin/feedback. appVersion comes from the X-App-Version header.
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
        return await SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Feedback(ProfileHandlers.BuddyCaller(principal)), false,
            async me => SocialHttp.From(await feedback.SendAsync(me, request, version, ct)), ct);
    }

}
