using RentNearBy.Core.DTOs.Face;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class AdminFaceReviewHandlers
{
    private const string NoStore = "no-store";

    public static async Task<IResult> List(HttpContext http, IFaceReviewService review, string? status = null, string? cursor = null, int limit = 0)
    {
        var s = FaceAdminRules.Status(status);
        if (s is null) return BadRequestResponse("Unknown status");
        return Map(await review.ListAsync(s, cursor, limit, http.RequestAborted), page => OkResponse(page));
    }

    public static async Task<IResult> Detail(Guid id, HttpContext http, IFaceReviewService review)
    {
        http.Response.Headers.CacheControl = NoStore;
        return Map(await review.DetailAsync(id, http.RequestAborted), d => OkResponse(d));
    }

    public static async Task<IResult> Approve(Guid id, HttpContext http, IFaceReviewService review)
        => Map(await review.ApproveAsync(id, AdminActionLog.AdminId(http.User), http.RequestAborted), _ => NoContentResponse());

    public static async Task<IResult> Reject(Guid id, FaceRejectRequest? request, HttpContext http, IFaceReviewService review)
    {
        if (FaceAdminRules.Chip(request?.Reason) is not { } chip) return BadRequestResponse("Pick one of the listed reasons", "InvalidReason");
        return Map(await review.RejectAsync(id, AdminActionLog.AdminId(http.User), chip, http.RequestAborted), _ => NoContentResponse());
    }

    public static async Task<IResult> Retake(Guid id, FaceRetakeRequest? request, HttpContext http, IFaceReviewService review)
    {
        if (FaceAdminRules.NoteTooLong(request?.Note)) return BadRequestResponse("The note is too long", "NoteTooLong");
        return Map(await review.RetakeAsync(id, AdminActionLog.AdminId(http.User), request?.Note, http.RequestAborted), _ => NoContentResponse());
    }

    public static async Task<IResult> DismissDuplicate(Guid id, HttpContext http, IFaceReviewService review)
        => Map(await review.DismissDuplicateAsync(id, http.RequestAborted), _ => NoContentResponse());

    public static async Task<IResult> UserFace(Guid id, HttpContext http, IFaceReviewService review)
        => Map(await review.UserFaceAsync(id, http.RequestAborted), s => OkResponse(s));

    // The audit row is written inside SelfieUrlAsync BEFORE the URL exists.
    public static async Task<IResult> Selfie(Guid id, HttpContext http, IFaceReviewService review)
    {
        http.Response.Headers.CacheControl = NoStore;
        var result = await review.SelfieUrlAsync(id, http.RequestAborted);
        return result.Outcome == FaceAdminOutcome.NotFound ? NotFoundResponse("Image missing") : Map(result, u => OkResponse(u));
    }

    public static async Task<IResult> Reset(Guid id, HttpContext http, IFaceReviewService review)
        => Map(await review.ResetAsync(id, http.RequestAborted), _ => NoContentResponse());

    private static IResult Map<T>(FaceAdminResult<T> result, Func<T, IResult> ok) => result.Outcome switch
    {
        FaceAdminOutcome.Ok => ok(result.Value!),
        FaceAdminOutcome.NotFound => NotFoundResponse("Not found"),
        FaceAdminOutcome.Conflict => ConflictResponse("This check was already decided or is no longer waiting.", result.Type ?? FaceAdminRules.ErrorAlreadyDecided),
        FaceAdminOutcome.Unavailable => ErrorResponse(StatusCodes.Status503ServiceUnavailable, "Not available right now. Try again in a little while.", result.Type ?? FaceAdminRules.ErrorStoreUnavailable),
        _ => BadRequestResponse("Invalid request", result.Type ?? "BadRequest"),
    };
}

public sealed class HttpFaceAdminAudit(IHttpContextAccessor accessor, ApplicationDbContext db) : IFaceAdminAudit
{
    public Task WriteAsync(string action, string targetType, Guid? targetId, string? reason, CancellationToken ct)
    {
        var http = accessor.HttpContext ?? throw new InvalidOperationException("An admin audit row needs a request.");
        return AdminActionLog.AuditAsync(http, db, action, targetType, targetId, reason, ct);
    }
}
