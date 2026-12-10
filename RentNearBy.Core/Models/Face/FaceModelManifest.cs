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

    // Embedder only. Pixel preprocessing (x - inputMean) / inputStd and the cosine limits of THIS model; required for every embedder but SFace.
    public float? InputMean { get; set; }
    public float? InputStd { get; set; }
    public float? MatchThreshold { get; set; }
    public float? DuplicateThreshold { get; set; }

    // "sface" as a whole word of the name or the file name (e.g. face_recognition_sface_<date>.onnx), so an existing models.json needs no change.
    public bool IsSFace => Words(Name).Concat(Words(File)).Contains("sface", StringComparer.OrdinalIgnoreCase);

    private static string[] Words(string value) => value.Split(['_', '-', '.', ' ', '/', '\\'], StringSplitOptions.RemoveEmptyEntries);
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
            if (m.Role == FaceModelRoles.Embedder) EmbedderProblems(m, problems);
        }
        return problems;
    }

    private static void EmbedderProblems(FaceModelEntry m, List<string> problems)
    {
        static bool Bad(float? v) => v is { } t && !(t > 0f && t <= 1f);
        if (Bad(m.MatchThreshold)) problems.Add($"matchThreshold of '{m.Name}' must be above 0 and at most 1.");
        if (Bad(m.DuplicateThreshold)) problems.Add($"duplicateThreshold of '{m.Name}' must be above 0 and at most 1.");
        if (m.DuplicateThreshold < m.MatchThreshold) problems.Add($"duplicateThreshold of '{m.Name}' must not be below its matchThreshold.");
        if (m.IsSFace)
        {
            if (m.InputMean is not null || m.InputStd is not null) problems.Add($"'{m.Name}' takes raw pixels: remove inputMean and inputStd.");
            return;
        }
        if (m.InputMean is not { } mean || !float.IsFinite(mean) || mean < 0f) problems.Add($"inputMean of '{m.Name}' is missing or not valid.");
        if (m.InputStd is not { } std || !float.IsFinite(std) || std <= 0f) problems.Add($"inputStd of '{m.Name}' is missing or not valid.");
        if (m.MatchThreshold is null) problems.Add($"matchThreshold of '{m.Name}' is missing.");
        if (m.DuplicateThreshold is null) problems.Add($"duplicateThreshold of '{m.Name}' is missing.");
        if (m.InputSize != 112) problems.Add($"inputSize of '{m.Name}' must be 112 (the aligned face crop).");
    }

    // The values of the manifest; the options values stand in for SFace only (they were set for that model).
    public (float Match, float Duplicate) Thresholds(float sfaceMatch, float sfaceDuplicate)
    {
        var e = Models.First(m => m.Role == FaceModelRoles.Embedder);
        var match = e.MatchThreshold ?? (e.IsSFace ? sfaceMatch : throw new InvalidDataException($"matchThreshold of '{e.Name}' is missing."));
        var duplicate = e.DuplicateThreshold ?? (e.IsSFace ? sfaceDuplicate : throw new InvalidDataException($"duplicateThreshold of '{e.Name}' is missing."));
        if (duplicate < match) throw new InvalidDataException($"The duplicate threshold of '{e.Name}' is below its match threshold.");
        return (match, duplicate);
    }

    // "<manifest version>:<12 hex of the hash over every model sha256>", so two builds with the same label but other weights differ.
    public string ModelVersion()
    {
        var all = string.Join("|", Models.OrderBy(m => m.Role).ThenBy(m => m.Name).Select(Fingerprint));
        var fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all)))[..12].ToLowerInvariant();
        var label = Version.Length > VersionColumnMax - 13 ? Version[..(VersionColumnMax - 13)] : Version;
        return $"{label}:{fp}";
    }

    public string EmbeddingModel()
    {
        var e = Models.First(m => m.Role == FaceModelRoles.Embedder);
        var print = e.IsSFace ? Fingerprint(e) : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Fingerprint(e)))).ToLowerInvariant();
        var s = $"{e.Name}-{e.Version}:{print[..12]}";
        return s.Length > VersionColumnMax ? s[..VersionColumnMax] : s;
    }

    // Another mean or std makes other vectors from the same weights, so it is part of a non-SFace embedder's identity. SFace stays the file hash.
    private static string Fingerprint(FaceModelEntry m)
    {
        var sha = m.Sha256.ToLowerInvariant();
        return m.Role != FaceModelRoles.Embedder || m.IsSFace ? sha : FormattableString.Invariant($"{sha}@{m.InputMean}/{m.InputStd}");
    }
}
