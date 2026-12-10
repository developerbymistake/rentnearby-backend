using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceStages;

// One rule for the verification check and the later photo check: a photo shows the person when ANY comparable-size face in it matches.
public static class FacePhotoMatch
{
    // Empty = no usable face (or not a readable picture). The detector already caps the faces per picture.
    public static IReadOnlyList<float[]> Vectors(IFaceModelSet models, IFaceImageDecoder decoder, byte[] jpeg, FaceStageOptions o)
    {
        try
        {
            var image = decoder.Decode(jpeg, o.DecodeMaxEdgePx);
            var faces = models.Detector.Detect(image).Where(f => f.Score >= o.MinFaceScore).ToList();
            var widest = faces.Count == 0 ? 0f : faces.Max(f => f.Width);
            return faces.Where(f => f.Width >= widest * o.ProfileFaceMinWidthRatio).Select(f => models.Embedder.Embed(image, f)).ToList();
        }
        catch (FaceImageInvalidException)
        {
            return [];
        }
    }

    public static float Best(float[] person, IReadOnlyList<float[]> faces) => faces.Count == 0 ? -1f : faces.Max(f => FaceEmbeddings.Cosine(person, f));

    public static bool Shows(float[] person, IReadOnlyList<float[]> faces, float matchThreshold) => faces.Count > 0 && Best(person, faces) >= matchThreshold;
}
