using RentNearBy.Core.Models;

namespace RentNearBy.Core.Entities;

public static class FaceCheckLimits
{
    public const int ModelVersionMax = 96;
    public const int IntegritySummaryMax = 80;
}

public class FaceCheck
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public string State { get; set; } = FaceCheckStates.Queued;
    public string? ReasonCode { get; set; }
    // Idempotency-Key of the frames request ("<sessionId>:<attempt>"); unique per user, so a repeat never makes a second row.
    public string IdempotencyKey { get; set; } = string.Empty;
    public string Challenge { get; set; } = string.Empty;
    public string ModelVersion { get; set; } = string.Empty;
    public short PhotoCount { get; set; }
    public short FrameCount { get; set; }
    public short Attempt { get; set; }
    public DateTime? StartedAt { get; set; }
    // A retry after a failed run is not claimed before this time (backoff); null = claimable now.
    public DateTime? NotBefore { get; set; }
    public DateTime? FinishedAt { get; set; }
    public float? MatchScore { get; set; }
    public float? SpoofScore { get; set; }
    public bool? ChallengePassed { get; set; }
    public string? IntegritySummary { get; set; }
    public bool DuplicateFlag { get; set; }
    public Guid? DuplicateOfUserId { get; set; }
    public string? DeviceHash { get; set; }
    public float? Latitude { get; set; }
    public float? Longitude { get; set; }
    public short? AccuracyM { get; set; }
    public bool? MockLocation { get; set; }
    public string? IpCity { get; set; }
    public byte[]? Embedding { get; set; }
    // Profile photos the check compared; the two other lists are the ones with no face / no match.
    public Guid[] PhotoIds { get; set; } = [];
    public Guid[] NoFacePhotoIds { get; set; } = [];
    public Guid[] NoMatchPhotoIds { get; set; } = [];
    public float? Protrusion { get; set; }
    public bool LandmarkMismatch { get; set; }
    public string[] FramePaths { get; set; } = [];
    public DateTime? FramesExpireAt { get; set; }
    public Guid? DecidedByAdminId { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? Decision { get; set; }
    public string? DecisionReason { get; set; }
}
