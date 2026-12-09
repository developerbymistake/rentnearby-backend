using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RentNearBy.Core.Models.Face;

public static class FaceModelRoles
{
    public const string Detector = "detector";
    public const string Embedder = "embedder";
    public const string Spoof = "spoof";
}

// One line of models.json. Scale and InputSize are model facts (crop scale of a spoof model, square input edge in px).
public sealed class FaceModelEntry
{
    public string Role { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public int InputSize { get; set; }
    public float Scale { get; set; }
}

public sealed class FaceModelManifest
{
    public const int VersionColumnMax = 96;

    public string Version { get; set; } = string.Empty;
    public List<FaceModelEntry> Models { get; set; } = [];

    public static FaceModelManifest Parse(string json)
    {
        var manifest = JsonSerializer.Deserialize<FaceModelManifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("models.json is empty.");
        var problems = manifest.Problems();
        if (problems.Count > 0) throw new InvalidDataException("models.json is not valid: " + string.Join(" ", problems));
        return manifest;
    }

    public List<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Version)) problems.Add("version is missing.");
        if (Models.Count(m => m.Role == FaceModelRoles.Detector) != 1) problems.Add("exactly one detector is required.");
        if (Models.Count(m => m.Role == FaceModelRoles.Embedder) != 1) problems.Add("exactly one embedder is required.");
        if (!Models.Any(m => m.Role == FaceModelRoles.Spoof)) problems.Add("at least one spoof model is required.");
        foreach (var m in Models)
        {
            if (m.Role is not (FaceModelRoles.Detector or FaceModelRoles.Embedder or FaceModelRoles.Spoof)) problems.Add($"unknown role '{m.Role}'.");
            if (string.IsNullOrWhiteSpace(m.File) || m.File.Contains("..") || Path.IsPathRooted(m.File)) problems.Add($"file '{m.File}' must be a relative name inside the model folder.");
            if (m.Sha256.Length != 64 || !m.Sha256.All(Uri.IsHexDigit)) problems.Add($"sha256 of '{m.Name}' is not 64 hex characters.");
            if (string.IsNullOrWhiteSpace(m.Name) || string.IsNullOrWhiteSpace(m.Version)) problems.Add("a model needs name and version.");
            if (m.InputSize < 16) problems.Add($"inputSize of '{m.Name}' is missing.");
            if (m.Role == FaceModelRoles.Spoof && m.Scale < 1f) problems.Add($"scale of '{m.Name}' is missing.");
        }
        return problems;
    }

    // "<manifest version>:<12 hex of the hash over every model sha256>", so two builds with the same label but other weights differ.
    public string ModelVersion()
    {
        var all = string.Join("|", Models.OrderBy(m => m.Role).ThenBy(m => m.Name).Select(m => m.Sha256.ToLowerInvariant()));
        var fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all)))[..12].ToLowerInvariant();
        var label = Version.Length > VersionColumnMax - 13 ? Version[..(VersionColumnMax - 13)] : Version;
        return $"{label}:{fp}";
    }

    public string EmbeddingModel()
    {
        var e = Models.First(m => m.Role == FaceModelRoles.Embedder);
        var s = $"{e.Name}-{e.Version}:{e.Sha256[..12].ToLowerInvariant()}";
        return s.Length > VersionColumnMax ? s[..VersionColumnMax] : s;
    }
}
