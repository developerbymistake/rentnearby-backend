namespace RentNearBy.Core.Entities;

// One friend notice per recipient, per creator, per IST day.
public class FriendPostSend
{
    public Guid RecipientId { get; set; }
    public Guid CreatorId { get; set; }
    public DateOnly DayIst { get; set; }
    public Guid TripId { get; set; }
    public DateTime CreatedAt { get; set; }
}
