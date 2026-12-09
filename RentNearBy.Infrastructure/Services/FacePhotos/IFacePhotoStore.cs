namespace RentNearBy.Infrastructure.Services.FacePhotos;

// Face pictures in the separate Cloudinary face account, type "authenticated" only. Nothing here returns a public URL; the only URL is a 60 s signed one for the admin.
// Deleting through this interface is the LAST step: callers put the path into CloudinaryDeletions first (FaceDeletionQueue), never delete inline alone.
public interface IFacePhotoStore
{
    Task<string> SaveFrameAsync(Guid userId, Guid checkId, Stream input, CancellationToken ct = default);

    Task<byte[]?> ReadAsync(Guid userId, string publicId, CancellationToken ct = default);

    string SignedUrl(Guid userId, string publicId);

    Task<string> CopyToApprovedAsync(Guid userId, string framePath, CancellationToken ct = default);

    Task DeleteAsync(string publicId, CancellationToken ct = default);

    Task DeleteAllForUserAsync(Guid userId, CancellationToken ct = default);

    Task<bool> PingAsync();
}

public sealed class FaceStoreException(string message, Exception? inner = null) : InvalidOperationException(message, inner);
