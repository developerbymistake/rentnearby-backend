using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Core.Interfaces.Face;

// JPEG bytes -> RGB pixels for the models. A bytes array that is not a decodable image throws (a failed run, never a verdict).
public interface IFaceImageDecoder
{
    FaceImage Decode(byte[] jpeg, int maxEdgePx);
}

public enum IntegrityOutcome { Trusted, Untrusted, Unavailable }

// Summary is short, held in FaceChecks.IntegritySummary (80) and shown to the admin: never the token.
public sealed record IntegrityVerdict(IntegrityOutcome Outcome, string Summary);

public interface IFaceIntegrityVerifier
{
    Task<IntegrityVerdict> VerifyAsync(string? token, string expectedNonce, CancellationToken ct = default);
}

public interface IFaceProfilePhotos
{
    Task<IReadOnlyList<FaceProfilePhoto>> LoadAsync(Guid userId, int max, CancellationToken ct = default);
}

public sealed record FaceProfilePhoto(Guid Id, byte[] Bytes);

public sealed record DuplicateScan(Guid? OtherUserId, bool Complete);

public interface IFaceEmbeddingIndex
{
    Task<DuplicateScan> FindAsync(float[] query, IReadOnlyList<string> modelKeys, Guid exceptUser, float threshold, CancellationToken ct = default);

    void Add(Guid userId, string modelKey, float[] vector);
}
