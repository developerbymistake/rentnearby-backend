using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Infrastructure.Services.FaceModels;

// Fake models for unit tests and staging load runs (Face:Models:UseFake, never in Production). Configurable latency and failure rate.
// The "face" is a centred box; the embedding is a 128-value luminance fingerprint, so the same picture gives the same vector and similar pictures score high.
public sealed class FakeFaceModels(int latencyMilliseconds = 0, double failureRate = 0, float liveScore = 0.95f, Func<double>? random = null)
    : IFaceDetector, ISpoofClassifier, IFaceEmbedder
{
    public const int FingerprintWidth = 16;
    public const int FingerprintHeight = 8;

    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;
    private long _calls;

    public long Calls => Interlocked.Read(ref _calls);
    public int Dimensions => FingerprintWidth * FingerprintHeight;

    public IReadOnlyList<DetectedFace> Detect(FaceImage image)
    {
        Work();
        float w = image.Width * 0.5f, h = image.Height * 0.5f, x = image.Width * 0.25f, y = image.Height * 0.25f;
        FacePoint P(float fx, float fy) => new(x + w * fx, y + h * fy);
        return [new DetectedFace(x, y, w, h, 0.99f, [P(0.3f, 0.35f), P(0.7f, 0.35f), P(0.5f, 0.55f), P(0.35f, 0.75f), P(0.65f, 0.75f)])];
    }

    public SpoofScore Score(FaceImage image, DetectedFace face)
    {
        Work();
        return new SpoofScore(liveScore, 1);
    }

    public float[] Embed(FaceImage image, DetectedFace face)
    {
        Work();
        var small = FaceImageOps.ResizeBilinear(image, FingerprintWidth, FingerprintHeight);
        var v = new float[Dimensions];
        for (var i = 0; i < v.Length; i++) v[i] = (small.Rgb[i * 3] + small.Rgb[i * 3 + 1] + small.Rgb[i * 3 + 2]) / 3f;
        var mean = v.Average();
        for (var i = 0; i < v.Length; i++) v[i] -= mean;
        return FaceImageOps.L2Normalize(v);
    }

    private void Work()
    {
        Interlocked.Increment(ref _calls);
        if (latencyMilliseconds > 0) Thread.Sleep(latencyMilliseconds);
        if (failureRate > 0 && _random() < failureRate) throw new FaceModelException("Injected model failure.");
    }

    // The fake stands in for SFace: it takes the options thresholds.
    public IFaceModelSet AsSet(FaceStageOptions? stage = null)
    {
        stage ??= new FaceStageOptions();
        return new FaceModelSet(this, this, this, "fake:000000000000", "fake-fingerprint:000000000000",
            [new("detector", "fake", "0", new string('0', 64)), new("spoof", "fake", "0", new string('0', 64)), new("embedder", "fake", "0", new string('0', 64))],
            stage.RejectBelowMatch, stage.DuplicateAbove);
    }
}
