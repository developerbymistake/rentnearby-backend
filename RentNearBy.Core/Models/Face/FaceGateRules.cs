using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models.Face;

// The gate of create and join (N-21, spec 4.3): only Users.FaceStatus = Verified opens it, and only while FACE_GATE is on.
// data.state of FaceVerifyRequired tells the app which sheet to open. It never says how the check works (N-52/N-53); the gate error carries no hint.
public static class FaceGateRules
{
    public const string NeedsPhotos = "NeedsPhotos";
    public const string NotVerified = "NotVerified";
    public const string UnderReview = "UnderReview";
    public const string Rejected = "Rejected";

    public static readonly IReadOnlyList<string> States = [NeedsPhotos, NotVerified, UnderReview, Rejected];

    public static bool Open(string? faceStatus) => faceStatus == FaceStatuses.Verified;

    public static bool NeedsPhotoCount(string? faceStatus) => faceStatus is not (FaceStatuses.Checking or FaceStatuses.Review or FaceStatuses.Verified);

    public static string State(string? faceStatus, int photoCount, int minPhotos = SocialLimits.PhotosMin) => faceStatus switch
    {
        FaceStatuses.Checking or FaceStatuses.Review => UnderReview,
        _ when photoCount < minPhotos => NeedsPhotos,
        FaceStatuses.Rejected => Rejected,
        _ => NotVerified,
    };
}
