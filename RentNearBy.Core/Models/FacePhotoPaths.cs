namespace RentNearBy.Core.Models;

// Cloudinary public ids of the face account. Every id is generated here; a stored or received path that does not belong to the user is never read, signed or deleted.
public static class FacePhotoPaths
{
    public const string DeliveryType = CloudinaryDeliveryTypes.Authenticated;
    public const int SignedUrlSeconds = 60;

    public static string UserPrefix(Guid userId) => $"bakhli/user_{userId}/";

    public static string FramesRoot(Guid userId) => $"{UserPrefix(userId)}face/";

    public static string FrameFolder(Guid userId, Guid checkId) => $"{FramesRoot(userId)}{checkId}/";

    public static string ApprovedFolder(Guid userId) => $"{UserPrefix(userId)}face_approved/";

    public static string NewFrameId(Guid userId, Guid checkId) => $"{FrameFolder(userId, checkId)}{Guid.NewGuid()}";

    public static string NewApprovedId(Guid userId) => $"{ApprovedFolder(userId)}{Guid.NewGuid()}";

    public static bool IsFrame(string? path, Guid userId) => Belongs(path, FramesRoot(userId));

    public static bool IsApproved(string? path, Guid userId) => Belongs(path, ApprovedFolder(userId));

    public static bool Belongs(string? path, Guid userId) => IsFrame(path, userId) || IsApproved(path, userId);

    // Prefix plus plain id characters only: no "..", no query, no extra slash tricks.
    private static bool Belongs(string? path, string folder)
    {
        if (path is null || path.Length <= folder.Length || path.Length > 300 || !path.StartsWith(folder, StringComparison.Ordinal)) return false;
        foreach (var c in path.AsSpan(folder.Length))
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/')) return false;
        return !path.Contains("//", StringComparison.Ordinal);
    }
}
