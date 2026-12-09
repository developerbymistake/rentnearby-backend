using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Core.Interfaces.Face;

public interface IFaceDetector
{
    IReadOnlyList<DetectedFace> Detect(FaceImage image);
}

public interface ISpoofClassifier
{
    SpoofScore Score(FaceImage image, DetectedFace face);
}

public interface IFaceEmbedder
{
    int Dimensions { get; }

    float[] Embed(FaceImage image, DetectedFace face);
}

public sealed record FaceModelInfo(string Role, string Name, string Version, string Sha256);

public interface IFaceModelSet
{
    IFaceDetector Detector { get; }
    ISpoofClassifier Spoof { get; }
    IFaceEmbedder Embedder { get; }

    string ModelVersion { get; }
    // Embedder name + version only: vectors of different embedders must never be compared.
    string EmbeddingModel { get; }
    IReadOnlyList<FaceModelInfo> Models { get; }
}
