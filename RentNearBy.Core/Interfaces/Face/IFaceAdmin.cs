using RentNearBy.Core.DTOs.Face;

namespace RentNearBy.Core.Interfaces.Face;

public enum FaceAdminOutcome { Ok, NotFound, Conflict, Unavailable, Invalid }

public sealed record FaceAdminResult<T>(FaceAdminOutcome Outcome, T? Value = default, string? Type = null)
{
    public static FaceAdminResult<T> Ok(T value) => new(FaceAdminOutcome.Ok, value);
    public static FaceAdminResult<T> NotFound() => new(FaceAdminOutcome.NotFound);
    public static FaceAdminResult<T> Conflict(string? type = null) => new(FaceAdminOutcome.Conflict, default, type);
    public static FaceAdminResult<T> Unavailable(string type) => new(FaceAdminOutcome.Unavailable, default, type);
    public static FaceAdminResult<T> Invalid(string? type = null) => new(FaceAdminOutcome.Invalid, default, type);
}

// The admin's audit row (AdminAuditLog). Implemented by the API from the request principal, so the service never sees HttpContext.
public interface IFaceAdminAudit
{
    Task WriteAsync(string action, string targetType, Guid? targetId, string? reason, CancellationToken ct);
}

public interface IFaceReviewService
{
    Task<FaceAdminResult<FaceReviewPageDto>> ListAsync(string status, string? cursor, int limit, CancellationToken ct);

    Task<FaceAdminResult<FaceReviewDetailDto>> DetailAsync(Guid checkId, CancellationToken ct);

    Task<FaceAdminResult<bool>> ApproveAsync(Guid checkId, Guid? adminId, CancellationToken ct);

    // reason = one of FaceAdminRules.RejectChips (the caller checked); internal only.
    Task<FaceAdminResult<bool>> RejectAsync(Guid checkId, Guid? adminId, string reason, CancellationToken ct);

    Task<FaceAdminResult<bool>> RetakeAsync(Guid checkId, Guid? adminId, string? note, CancellationToken ct);

    Task<FaceAdminResult<bool>> DismissDuplicateAsync(Guid checkId, CancellationToken ct);

    Task<FaceAdminResult<FaceUserSummaryDto>> UserFaceAsync(Guid userId, CancellationToken ct);

    Task<FaceAdminResult<FaceSelfieUrlDto>> SelfieUrlAsync(Guid userId, CancellationToken ct);

    Task<FaceAdminResult<bool>> ResetAsync(Guid userId, CancellationToken ct);
}

public interface IFaceReverify
{
    Task<bool> OnReportUpheldAsync(Guid reportedUserId, CancellationToken ct);
}
