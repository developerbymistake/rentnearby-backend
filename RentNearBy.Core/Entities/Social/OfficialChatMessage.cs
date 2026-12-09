namespace RentNearBy.Core.Entities.Social;

public class OfficialChatMessage
{
    public Guid Id { get; set; }
    public long Seq { get; set; }
    public string Body { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? CreatedByAdminId { get; set; }
    public bool IsWelcome { get; set; }
    public DateTime? AudienceFrom { get; set; }
    public DateTime? SupersededAt { get; set; }
    public bool PushSent { get; set; }
    public int RecipientsAtSend { get; set; }
    public DateTime? DeletedAt { get; set; }
}
