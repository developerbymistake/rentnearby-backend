using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceStages;

// One rule for the verification check and the later photo check: a photo shows the person when ANY face in it matches.
public static class FacePhotoMatch
{
    // Empty = no usable face (or not a readable picture). The detector already caps the faces per picture.
    public static IReadOnlyList<float[]> Vectors(IFaceModelSet models, IFaceImageDecoder decoder, byte[] jpeg, FaceStageOptions o)
    {
        try
        {
            var image = decoder.Decode(jpeg, o.DecodeMaxEdgePx);
            return models.Detector.Detect(image).Where(f => f.Score >= o.MinFaceScore).Select(f => models.Embedder.Embed(image, f)).ToList();
        }
        catch (FaceImageInvalidException)
        {
            return [];
        }
    }

    public static float Best(float[] person, IReadOnlyList<float[]> faces) => faces.Count == 0 ? -1f : faces.Max(f => FaceEmbeddings.Cosine(person, f));

    public static bool Shows(float[] person, IReadOnlyList<float[]> faces, FaceStageOptions o) => faces.Count > 0 && Best(person, faces) >= o.RejectBelowMatch;
}
