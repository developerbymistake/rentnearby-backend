namespace RentNearBy.Core.Entities.Social;

// Table "TripJoinRequests": requests to join a public outing, and link redeems on a gender-limited outing (ViaLink).
public class TripJoinRequest
{
    public Guid Id { get; set; }
    public Guid TripId { get; set; }
    public Guid OwnerUserId { get; set; }
    public Guid RequesterId { get; set; }
    public Guid ClientRequestId { get; set; }
    public string? Note { get; set; }
    public bool ViaLink { get; set; }
    public string Status { get; set; } = "Waiting";
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}
