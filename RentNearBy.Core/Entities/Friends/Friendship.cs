namespace RentNearBy.Core.Entities.Friends;

// Table FriendSql.FriendshipsTable: two rows per pair, written and deleted together.
public class Friendship
{
    public Guid UserId { get; set; }
    public Guid FriendUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? RequestId { get; set; }
    public DateTime? SeenAt { get; set; }
}
