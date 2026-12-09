using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Infrastructure.Services.FaceAdmin;

public sealed class FaceReverifyService(FaceReviewService review, IOptions<FaceAdminOptions> options) : IFaceReverify
{
    public async Task<bool> OnReportUpheldAsync(Guid reportedUserId, CancellationToken ct)
    {
        if (!options.Value.ReverifyOnUpheldReport) return false;
        var summary = await review.UserFaceAsync(reportedUserId, ct);
        if (summary.Outcome != FaceAdminOutcome.Ok || summary.Value!.Status != FaceStatuses.Verified) return false;
        await review.ResetCoreAsync(reportedUserId, AdminAuditActions.FaceReverify, ct);
        return true;
    }
}
