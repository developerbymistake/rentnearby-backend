namespace RentNearBy.Core.Entities;

public class FaceVerification
{
    public Guid UserId { get; set; }
    public Guid CheckId { get; set; }
    public DateTime VerifiedAt { get; set; }
    public Guid? ApprovedByAdminId { get; set; }
    public float MatchScore { get; set; }
    public float SpoofScore { get; set; }
    public string ChallengeResult { get; set; } = string.Empty;
    public string IntegritySummary { get; set; } = string.Empty;
    public string DeviceHash { get; set; } = string.Empty;
    public float Latitude { get; set; }
    public float Longitude { get; set; }
    public short AccuracyM { get; set; }
    public bool MockLocation { get; set; }
    public string? IpCity { get; set; }
    public byte[] Embedding { get; set; } = [];
    public string EmbeddingModel { get; set; } = string.Empty;
    public string? SelfiePath { get; set; }
    public string SelfieModelVersion { get; set; } = string.Empty;
}
