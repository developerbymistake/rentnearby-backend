using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// FaceVerifyRequired for create and join (spec 4.3). The caller reads the status in a statement it already runs and asks for
// the refusal only when the gate is on; the photo count is read here, once, and only for a refusal that needs it.
public static class FaceGate
{
    internal const string PhotoCountSql = """SELECT count(*)::int AS "Value" FROM "UserPhotos" WHERE "UserId" = @me""";

    public static async Task<SocialSql.GuardFail?> RefusalAsync(ApplicationDbContext db, Guid me, string? faceStatus, CancellationToken ct)
    {
        if (FaceGateRules.Open(faceStatus)) return null;
        var photos = FaceGateRules.NeedsPhotoCount(faceStatus)
            ? (await db.Database.SqlQueryRaw<int>(PhotoCountSql, Uuid("me", me)).ToListAsync(ct)).FirstOrDefault()
            : SocialLimits.PhotosMin;
        return new SocialSql.GuardFail(SocialErrorTypes.FaceVerifyRequired, new { state = FaceGateRules.State(faceStatus, photos) });
    }
}
