namespace RentNearBy.Core.Entities.Social;

// Table "ProfileViewDays": views of one person on one IST day. The count shown = the sum of at most 30 rows.
public class ProfileViewDay
{
    public Guid ViewedUserId { get; set; }
    public DateOnly Day { get; set; }
    public int Count { get; set; }
}
