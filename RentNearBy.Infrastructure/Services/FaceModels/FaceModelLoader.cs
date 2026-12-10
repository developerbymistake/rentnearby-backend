using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceModels;

// Reads models.json, checks the sha256 of every file, opens each session ONCE. Called once per worker process; never per check.
public static class FaceModelLoader
{
    public static FaceModelSet Load(string dir, int onnxThreads, FaceModelOptions options, FaceStageOptions? stage = null)
    {
        stage ??= new FaceStageOptions();
        if (string.IsNullOrWhiteSpace(dir)) throw new FaceModelException($"{FaceModelOptions.DirEnvironmentVariable} is not set.");
        var manifestPath = Path.Combine(dir, FaceModelOptions.ManifestFileName);
        if (!File.Exists(manifestPath)) throw new FaceModelException($"{FaceModelOptions.ManifestFileName} was not found in the model folder.");
        var manifest = ParseManifest(File.ReadAllText(manifestPath));
        float match, duplicate;
        try { (match, duplicate) = manifest.Thresholds(stage.RejectBelowMatch, stage.DuplicateAbove); }
        catch (InvalidDataException e) { throw new FaceModelException(e.Message, e); }

        var opened = new List<InferenceSession>();
        try
        {
            foreach (var m in manifest.Models) VerifyFile(Path.Combine(dir, m.File), m);
            InferenceSession Open(FaceModelEntry m) { var s = OnnxSessions.Open(Path.Combine(dir, m.File), onnxThreads); opened.Add(s); return s; }

            var det = manifest.Models.Single(m => m.Role == FaceModelRoles.Detector);
            var emb = manifest.Models.Single(m => m.Role == FaceModelRoles.Embedder);
            var detector = new OnnxYuNetDetector(Open(det), det.InputSize, options);
            var embedder = FaceEmbedders.Create(Open(emb), emb);
            var spoof = new OnnxSpoofClassifier(manifest.Models.Where(m => m.Role == FaceModelRoles.Spoof).Select(m => (Open(m), m.Scale, m.InputSize)).ToList());
            return new FaceModelSet(detector, spoof, embedder, manifest.ModelVersion(), manifest.EmbeddingModel(),
                manifest.Models.Select(m => new FaceModelInfo(m.Role, m.Name, m.Version, m.Sha256.ToLowerInvariant())).ToList(), match, duplicate, opened);
        }
        catch
        {
            foreach (var s in opened) s.Dispose();
            throw;
        }
    }

    public static FaceModelManifest ParseManifest(string json)
    {
        try { return FaceModelManifest.Parse(json); }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException) { throw new FaceModelException(e.Message, e); }
    }

    public static void VerifyFile(string path, FaceModelEntry entry)
    {
        if (!File.Exists(path)) throw new FaceModelException($"Model file for '{entry.Name}' is missing.");
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new FaceModelException($"Model file for '{entry.Name}' does not match its sha256 in {FaceModelOptions.ManifestFileName}.");
    }
}

// The loaded models of this process. Disposed with the host.
public sealed class FaceModelSet(IFaceDetector detector, ISpoofClassifier spoof, IFaceEmbedder embedder, string modelVersion, string embeddingModel,
    IReadOnlyList<FaceModelInfo> models, float matchThreshold, float duplicateThreshold, IReadOnlyList<IDisposable>? owned = null) : IFaceModelSet, IDisposable
{
    public IFaceDetector Detector { get; } = detector;
    public ISpoofClassifier Spoof { get; } = spoof;
    public IFaceEmbedder Embedder { get; } = embedder;
    public string ModelVersion { get; } = modelVersion;
    public string EmbeddingModel { get; } = embeddingModel;
    public float MatchThreshold { get; } = matchThreshold;
    public float DuplicateThreshold { get; } = duplicateThreshold;
    public IReadOnlyList<FaceModelInfo> Models { get; } = models;

    public void Dispose()
    {
        foreach (var o in owned ?? []) o.Dispose();
    }
}
