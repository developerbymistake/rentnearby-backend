namespace RentNearBy.Core.Entities.Social;

// Table "ProfileViews": one row per (viewed, IST day, viewer), written only by the profile-view drain job. Kept 30 days.
public class ProfileView
{
    public Guid ViewedUserId { get; set; }
    public DateOnly ViewDate { get; set; }
    public Guid ViewerUserId { get; set; }
    public DateTime CreatedAt { get; set; }
}
