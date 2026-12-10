namespace RentNearBy.Core.DTOs.Face;

// Admin photo-check review. No picture URL, selfie path, embedding or device hash is ever in a list row; the detail carries 60 s signed frame URLs only.
public sealed class FaceReviewRowDto
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? HomeCity { get; set; }
    public IReadOnlyList<string> Flags { get; set; } = [];
    public long AgeSeconds { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Decision { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
}

public sealed class FaceReviewPageDto
{
    public IReadOnlyList<FaceReviewRowDto> Items { get; set; } = [];
    public bool HasMore { get; set; }
    public string? NextCursor { get; set; }
}

public sealed class FaceLocationDto
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int? AccuracyM { get; set; }
    public bool? Mock { get; set; }
    public string? IpCity { get; set; }
}

public sealed class FaceDuplicateDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PhoneMasked { get; set; }
    public bool Verified { get; set; }
}

public sealed class FaceReviewDetailDto
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? HomeCity { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Decision { get; set; }
    public string? DecisionReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public IReadOnlyList<string> Flags { get; set; } = [];
    public IReadOnlyList<string> FrameUrls { get; set; } = [];
    public IReadOnlyList<string> PhotoUrls { get; set; } = [];
    // One per PhotoUrls entry: match, noMatch, noFace or notChecked (added after the check, or the check's data is gone).
    public IReadOnlyList<string> PhotoChecks { get; set; } = [];
    public float? Protrusion { get; set; }
    public int UrlExpiresInSeconds { get; set; }
    public float? MatchScore { get; set; }
    public float? SpoofScore { get; set; }
    public string Challenge { get; set; } = string.Empty;
    public bool? ChallengePassed { get; set; }
    public string? IntegritySummary { get; set; }
    public string ModelVersion { get; set; } = string.Empty;
    public FaceLocationDto? Location { get; set; }
    public int DeviceAccounts { get; set; }
    public FaceDuplicateDto? Duplicate { get; set; }
    public int TriesToday { get; set; }
}

public sealed class FaceUserSummaryDto
{
    public Guid UserId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime? VerifiedAt { get; set; }
    public Guid? ApprovedByAdminId { get; set; }
    public string? ApprovedByName { get; set; }
    // The record of the last approval is kept after a reset (the user is then not Verified).
    public bool Reset { get; set; }
    public bool HasSelfie { get; set; }
}

public sealed class FaceSelfieUrlDto
{
    public string Url { get; set; } = string.Empty;
    public int ExpiresInSeconds { get; set; }
}

public sealed class FaceRejectRequest
{
    public string? Reason { get; set; }
}

public sealed class FaceRetakeRequest
{
    public string? Note { get; set; }
}
