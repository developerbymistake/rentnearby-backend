namespace RentNearBy.Core.Entities.Social;

// Table "ChatRoomMembers". ListBucket P People, T Trips, R Requests, X hidden. For trip rooms UnreadCount and SortAt are
// never written: unread is computed from ChatRooms.LastSeq, LastReadSeq and FirstLiveSeq.
public class ChatRoomMember
{
    public Guid RoomId { get; set; }
    public Guid UserId { get; set; }
    public long LastReadSeq { get; set; }
    public int UnreadCount { get; set; }
    public string ListBucket { get; set; } = "P";
    public long ClearedUpToSeq { get; set; }
    public long JoinedSeq { get; set; }
    // Messages this member sent in the room (never lowered by the 24 h purge); a Free member may send one (owner 2026-11-28).
    public int SentCount { get; set; }
    public DateTime? LeftAt { get; set; }
    // Per-room mute: no push for this room. The only switch that silences a trip room.
    public bool Muted { get; set; }
    public DateTime SortAt { get; set; }
}
