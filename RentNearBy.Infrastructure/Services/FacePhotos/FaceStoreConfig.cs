using Microsoft.Extensions.Configuration;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

// The face pictures live in a SEPARATE Cloudinary account (N-17). Keys come from server secrets only.
public static class FaceStoreConfig
{
    public const string CloudNameKey = "CLOUDINARY_FACE_CLOUD_NAME";
    public const string ApiKeyKey = "CLOUDINARY_FACE_API_KEY";
    public const string ApiSecretKey = "CLOUDINARY_FACE_API_SECRET";

    public static string? CloudName(IConfiguration c) => Pick(c[CloudNameKey], c["Cloudinary:Face:CloudName"]);

    public static string? ApiKey(IConfiguration c) => Pick(c[ApiKeyKey], c["Cloudinary:Face:ApiKey"]);

    public static string? ApiSecret(IConfiguration c) => Pick(c[ApiSecretKey], c["Cloudinary:Face:ApiSecret"]);

    public static IReadOnlyList<string> MissingKeys(IConfiguration c)
    {
        var missing = new List<string>();
        if (CloudName(c) is null) missing.Add(CloudNameKey);
        if (ApiKey(c) is null) missing.Add(ApiKeyKey);
        if (ApiSecret(c) is null) missing.Add(ApiSecretKey);
        return missing;
    }

    public static bool IsConfigured(IConfiguration c) => MissingKeys(c).Count == 0;

    public static bool SameAccountAsMain(IConfiguration c)
    {
        var main = Pick(c["CLOUDINARY_CLOUD_NAME"], c["Cloudinary:CloudName"]);
        return main is not null && string.Equals(main, CloudName(c), StringComparison.OrdinalIgnoreCase);
    }

    public static bool WantsFace(IConfiguration c) => !bool.TryParse(c["Face:Enabled"], out var on) || on;

    public static bool FaceEnabled(IConfiguration c) => WantsFace(c) && IsConfigured(c) && !SameAccountAsMain(c);

    // Throws when the keys are missing or point at the main account. Message names keys only, never values.
    public static void Validate(IConfiguration c)
    {
        var missing = MissingKeys(c);
        if (missing.Count > 0) throw new InvalidOperationException($"{string.Join(", ", missing)} not configured.");
        if (SameAccountAsMain(c)) throw new InvalidOperationException("The face Cloudinary account must be a different account from the main one.");
    }

    private static string? Pick(string? a, string? b) => !string.IsNullOrWhiteSpace(a) ? a : !string.IsNullOrWhiteSpace(b) ? b : null;
}

public sealed record FaceStoreOptions(int BoxPx, int TargetBytes, int HardMaxBytes, long PixelCap, int DecodePermits, int DecodeWaitSeconds, int DownloadSeconds)
{
    public static FaceStoreOptions From(IConfiguration c)
    {
        var s = c.GetSection("Face:Store");
        return new FaceStoreOptions(
            Math.Clamp(Int(s["BoxPx"], 480), 240, 1280),
            Math.Clamp(Int(s["TargetBytes"], 100 * 1024), 20 * 1024, 300 * 1024),
            Math.Clamp(Int(s["HardMaxBytes"], 300 * 1024), 50 * 1024, 1024 * 1024),
            Math.Clamp(Int(s["PixelCap"], 12_000_000), 1_000_000, PhotoService.MaxPixels),
            Math.Clamp(Int(s["DecodePermits"], 2), 1, 16),
            Math.Clamp(Int(s["DecodeWaitSeconds"], 5), 1, 30),
            Math.Clamp(Int(s["DownloadSeconds"], 10), 2, 60));
    }

    private static int Int(string? v, int fallback) => int.TryParse(v, out var n) ? n : fallback;
}
