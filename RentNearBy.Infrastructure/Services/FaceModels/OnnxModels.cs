using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Infrastructure.Services.FaceModels;

// ONNX Runtime wrappers. One InferenceSession per model, created once per process (FaceModelLoader) and shared: Run is thread-safe.
// CPU only; threads per session come from Face:OnnxThreads so Face:WorkerCount x OnnxThreads can be sized against the container's cores.
public static class OnnxSessions
{
    public static InferenceSession Open(string path, int threads)
    {
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Max(1, threads),
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        try { return new InferenceSession(path, options); }
        catch (OnnxRuntimeException e) { throw new FaceModelException("A model file could not be opened.", e); }
    }

    public static DenseTensor<float> Input(float[] chw, int size) => new(chw, [1, 3, size, size]);
}

public sealed class OnnxYuNetDetector(InferenceSession session, int inputSize, FaceModelOptions options) : IFaceDetector
{
    private readonly string _input = session.InputMetadata.Keys.First();

    public IReadOnlyList<DetectedFace> Detect(FaceImage image)
    {
        var resized = FaceImageOps.ResizeBilinear(image, inputSize, inputSize);
        var tensor = OnnxSessions.Input(FaceImageOps.ToChw(resized, bgr: true), inputSize);
        using var results = session.Run([NamedOnnxValue.CreateFromTensor(_input, tensor)]);
        var heads = YuNetDecoder.Strides.Select(s => new YuNetDecoder.Head(
            Out(results, $"cls_{s}"), Out(results, $"obj_{s}"), Out(results, $"bbox_{s}"), Out(results, $"kps_{s}"))).ToList();
        var faces = YuNetDecoder.Decode(heads, inputSize, options.DetectScoreThreshold, options.DetectNmsThreshold, options.DetectMaxFaces);
        float sx = (float)image.Width / inputSize, sy = (float)image.Height / inputSize;
        return faces.Select(f => YuNetDecoder.ToSource(f, sx, sy)).ToList();
    }

    private static float[] Out(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> r, string name) =>
        r.FirstOrDefault(v => v.Name == name)?.AsEnumerable<float>().ToArray() ?? throw new FaceModelException("Detector output is missing.");
}

public sealed class OnnxSpoofClassifier(IReadOnlyList<(InferenceSession Session, float Scale, int InputSize)> models) : ISpoofClassifier
{
    public SpoofScore Score(FaceImage image, DetectedFace face)
    {
        var sum = 0f;
        foreach (var (session, scale, size) in models)
        {
            var crop = FaceImageOps.CropScaled(image, face, scale, size);
            var tensor = OnnxSessions.Input(FaceImageOps.ToChw(crop, bgr: true), size);
            using var results = session.Run([NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.First(), tensor)]);
            sum += RealProbability(results.First().AsEnumerable<float>().ToArray());
        }
        return new SpoofScore(sum / models.Count, models.Count);
    }

    public static float RealProbability(float[] logits)
    {
        if (logits.Length < 2) throw new FaceModelException("Spoof model output has an unexpected size.");
        var max = logits.Max();
        var exp = logits.Select(l => MathF.Exp(l - max)).ToArray();
        return exp[1] / exp.Sum();
    }
}

public sealed class OnnxSFaceEmbedder(InferenceSession session) : IFaceEmbedder
{
    private readonly string _input = session.InputMetadata.Keys.First();

    public int Dimensions => 128;

    public float[] Embed(FaceImage image, DetectedFace face)
    {
        var aligned = FaceImageOps.Align112(image, face.Landmarks);
        var tensor = OnnxSessions.Input(FaceImageOps.ToChw(aligned, bgr: false), 112);
        using var results = session.Run([NamedOnnxValue.CreateFromTensor(_input, tensor)]);
        var v = results.First().AsEnumerable<float>().ToArray();
        if (v.Length != Dimensions) throw new FaceModelException("Embedder output has an unexpected size.");
        return FaceImageOps.L2Normalize(v);
    }
}
