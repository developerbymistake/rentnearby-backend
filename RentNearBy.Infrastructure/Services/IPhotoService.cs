namespace RentNearBy.Infrastructure.Services;

public interface IPhotoService
{
    Task<(string url, string filePath)> SavePhotoAsync(Stream photoStream, string fileName, Guid userId, Guid listingId);
    // A picture only the admin sees (number plate): stored like a listing photo, without the safety check.
    Task<(string url, string filePath)> SaveProofPhotoAsync(Stream photoStream, string fileName, Guid userId, Guid listingId)
        => SavePhotoAsync(photoStream, fileName, userId, listingId);
    Task<(string url, string filePath)> SaveBannerAsync(Stream photoStream, string fileName, Guid districtId);
    Task<(string url, string filePath)> SaveProfilePhotoAsync(Stream photoStream, string fileName, Guid userId);
    Task DeletePhotoAsync(string filePath);
    Task DeleteRoomPhotosAsync(Guid userId, Guid listingId);
    Task DeleteAllUserPhotosAsync(Guid userId);
    Task<bool> PingAsync();
}
