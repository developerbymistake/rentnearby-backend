namespace RentNearBy.Core.DTOs.Face;

public sealed class FaceSessionDto
{
    public Guid SessionId { get; set; }
    public string Nonce { get; set; } = string.Empty;
    public string[] Steps { get; set; } = [];
    public DateTime ExpiresAt { get; set; }
    public int TriesLeft { get; set; }
    public string IntegrityNonce { get; set; } = string.Empty;
}

public sealed class FaceAcceptedDto
{
    public Guid CheckId { get; set; }
}

public sealed class FaceCheckStatusDto
{
    public string State { get; set; } = string.Empty;
    public int TriesLeft { get; set; }
    public DateTime? NextTryAt { get; set; }
    public string? Hint { get; set; }
}

public sealed class FaceLastResultDto
{
    public string State { get; set; } = string.Empty;
    public string? Hint { get; set; }
}

public sealed class FaceStatusDto
{
    public string Status { get; set; } = string.Empty;
    public DateTime? VerifiedAt { get; set; }
    public int TriesLeft { get; set; }
    public DateTime? NextTryAt { get; set; }
    public int PhotoCount { get; set; }
    public FaceLastResultDto? LastResult { get; set; }
}

// POST /face/sessions body (optional): the phone's stable device id, hashed server-side before it is used or stored.
public sealed class FaceSessionRequest
{
    public string? DeviceId { get; set; }
}

public sealed class FaceMetaRequest
{
    public string? Nonce { get; set; }
    public string? DeviceId { get; set; }
    public string? IntegrityToken { get; set; }
    public string? Lens { get; set; }
    public string? Orientation { get; set; }
    public int[]? StepTimingsMs { get; set; }
    public FaceLocationRequest? Location { get; set; }
    public System.Text.Json.JsonElement? Landmarks { get; set; }
}

public sealed class FaceLocationRequest
{
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public double? Accuracy { get; set; }
    public bool? Mock { get; set; }
}
