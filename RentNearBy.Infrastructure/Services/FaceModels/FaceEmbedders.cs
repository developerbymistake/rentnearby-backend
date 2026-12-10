using Microsoft.ML.OnnxRuntime;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Infrastructure.Services.FaceModels;

public static class FaceEmbedders
{
    public const int SFaceDimensions = 128;

    public static IFaceEmbedder Create(InferenceSession session, FaceModelEntry entry)
    {
        var shape = session.OutputMetadata.First().Value.Dimensions;
        if (entry.IsSFace)
        {
            CheckSFaceOutput(shape);
            return new OnnxSFaceEmbedder(session);
        }
        return new OnnxArcFaceEmbedder(session, OutputLength(shape, entry.Name), entry.InputMean!.Value, entry.InputStd!.Value);
    }

    // A size the file leaves open is accepted for SFace as before (every output is still checked).
    public static void CheckSFaceOutput(IReadOnlyList<int> shape)
    {
        if (shape.Count > 0 && shape[^1] > 0 && shape[^1] != SFaceDimensions)
            throw new FaceModelException($"The SFace output is {shape[^1]} long, not {SFaceDimensions}.");
    }

    public static int OutputLength(IReadOnlyList<int> shape, string name) =>
        shape.Count == 2 && shape[1] > 0 ? shape[1] : throw new FaceModelException($"The output size of '{name}' is not fixed in the model file.");

    // The aligned crop as RGB planes, (x - mean) / std: insightface ArcFaceONNX (swapRB on a BGR crop).
    public static float[] ArcFaceInput(FaceImage aligned, float mean, float std)
    {
        var t = FaceImageOps.ToChw(aligned, bgr: false);
        for (var i = 0; i < t.Length; i++) t[i] = (t[i] - mean) / std;
        return t;
    }
}

public sealed class OnnxArcFaceEmbedder(InferenceSession session, int dimensions, float inputMean, float inputStd) : IFaceEmbedder
{
    private readonly string _input = session.InputMetadata.Keys.First();

    public int Dimensions => dimensions;

    public float[] Embed(FaceImage image, DetectedFace face)
    {
        var aligned = FaceImageOps.Align112(image, face.Landmarks, zeroOutside: true);
        var tensor = OnnxSessions.Input(FaceEmbedders.ArcFaceInput(aligned, inputMean, inputStd), 112);
        using var results = session.Run([NamedOnnxValue.CreateFromTensor(_input, tensor)]);
        var v = results.First().AsEnumerable<float>().ToArray();
        if (v.Length != Dimensions) throw new FaceModelException("Embedder output has an unexpected size.");
        return FaceImageOps.L2Normalize(v);
    }
}
