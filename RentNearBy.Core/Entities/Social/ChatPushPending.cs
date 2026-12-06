namespace RentNearBy.Core.Entities.Social;

// Table "ChatPushPending". One row per stored chat message whose receivers' push is not confirmed yet: written in the message's own
// transaction, deleted by whoever writes the push, in the same statement as the push. ChatPushSweepJob repairs the rows that stay. Lives minutes at most.
public class ChatPushPending
{
    public Guid RoomId { get; set; }
    public long Seq { get; set; }
    public DateTime CreatedAt { get; set; }
}
