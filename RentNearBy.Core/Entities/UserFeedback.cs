namespace RentNearBy.Core.Entities;

// Table "UserFeedback": text sent from Settings "Send feedback". Kept 180 days.
public class UserFeedback
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? AppVersion { get; set; }
    public DateTime CreatedAt { get; set; }
}
