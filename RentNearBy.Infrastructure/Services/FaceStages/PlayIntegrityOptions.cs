using Microsoft.Extensions.Configuration;

namespace RentNearBy.Infrastructure.Services.FaceStages;

// PlayIntegrity:* values. Package and service account fall back to the PlayBilling ones (same app, same Google project is NOT VERIFIED: the
// Integrity API must be enabled for the project of that service account). Certificate digests fall back to AppLinks:Sha256Fingerprints.
public sealed record PlayIntegrityOptions(string PackageName, string? ServiceAccountJson, string? ServiceAccountJsonPath, IReadOnlyList<string> CertDigests, int MaxTokenAgeSeconds)
{
    public const string Section = "PlayIntegrity";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(PackageName)
        && (!string.IsNullOrWhiteSpace(ServiceAccountJson) || !string.IsNullOrWhiteSpace(ServiceAccountJsonPath))
        && CertDigests.Count > 0;

    public static PlayIntegrityOptions From(IConfiguration c)
    {
        var s = c.GetSection(Section);
        string? Pick(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var digests = s.GetSection("CertDigests").Get<string[]>() is { Length: > 0 } own ? own : c.GetSection("AppLinks:Sha256Fingerprints").Get<string[]>() ?? [];
        return new PlayIntegrityOptions(
            Pick(s["PackageName"], c["PlayBilling:PackageName"]) ?? string.Empty,
            Pick(s["ServiceAccountJson"], c["PlayBilling:ServiceAccountJson"]),
            Pick(s["ServiceAccountJsonPath"], c["PlayBilling:ServiceAccountJsonPath"]),
            digests.Where(d => !d.StartsWith("PUT_REAL", StringComparison.Ordinal)).ToList(),
            int.TryParse(s["MaxTokenAgeSeconds"], out var age) && age > 0 ? age : 1800);
    }
}
