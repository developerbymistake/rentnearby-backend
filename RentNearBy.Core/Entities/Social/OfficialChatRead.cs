namespace RentNearBy.Core.Entities.Social;

// Table "OfficialChatReads": read marker and mute of one traveller, created lazily on the first open (a user who never opens it costs no row).
public class OfficialChatRead
{
    public Guid UserId { get; set; }
    public long LastReadSeq { get; set; }
    public bool Muted { get; set; }
}
