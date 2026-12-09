using CloudinaryDotNet;
using CloudinaryDotNet.Actions;

namespace RentNearBy.Infrastructure.Services;

// One call deletes one page; follow the cursor until Cloudinary says nothing is left. Shared by the main and the face account.
internal static class CloudinaryPrefixDeleter
{
    private const int MaxPages = 50;

    public static async Task DeleteAsync(Cloudinary cloudinary, string prefix, string type)
    {
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var result = await cloudinary.DeleteResourcesAsync(new DelResParams { Prefix = prefix, Type = type, Invalidate = true, NextCursor = cursor });
            if (result.Error != null)
                throw new InvalidOperationException($"Cloudinary delete failed: {result.Error.Message}");
            if (!result.Partial || string.IsNullOrEmpty(result.NextCursor)) return;
            cursor = result.NextCursor;
        }
        throw new InvalidOperationException("Cloudinary delete failed: too many pages");
    }
}
