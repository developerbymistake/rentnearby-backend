namespace RentNearBy.Core.Interfaces.Face;

// The seam between the claim loop (BE-WORKER) and the stage pipeline (BE-STAGES / BE-MODELS). The worker owns claiming, retries, state moves and results;
// the runner owns decode, quality, challenge, spoof, match and duplicate. Any exception it throws is a retryable failure (once), never a verdict.
public interface IFaceStageRunner
{
    Task<FaceStageOutcome> RunAsync(FaceWorkItem item, IFaceStageClock clock, CancellationToken ct);
}

public interface IFaceStageClock
{
    IDisposable Stage(string name);
}

public sealed record FaceWorkItem(
    Guid CheckId, Guid UserId, string IdempotencyKey, string Challenge, int PhotoCount, int FrameCount, IReadOnlyList<string> FramePaths,
    string? DeviceHash, float? Latitude, float? Longitude, short? AccuracyM, bool? MockLocation, int Attempt, DateTime CreatedAt,
    string? PayloadJson = null, string? BenchPairDir = null);

public sealed record FacePassData(
    float MatchScore, float SpoofScore, bool ChallengePassed, string IntegritySummary, bool DuplicateFlag, Guid? DuplicateOfUserId,
    byte[] Embedding, IReadOnlyList<string> KeepFramePaths, string ModelVersion,
    // The profile photos that were compared, and which of them had no face / did not match (they reach the admin flagged).
    IReadOnlyList<Guid>? PhotoIds = null, IReadOnlyList<Guid>? NoFacePhotoIds = null, IReadOnlyList<Guid>? NoMatchPhotoIds = null,
    float? Protrusion = null, bool LandmarkMismatch = false);

public abstract record FaceStageOutcome
{
    public sealed record Rejected(string State, string ReasonCode, string? ModelVersion = null) : FaceStageOutcome;

    public sealed record Passed(FacePassData Data) : FaceStageOutcome;
}
