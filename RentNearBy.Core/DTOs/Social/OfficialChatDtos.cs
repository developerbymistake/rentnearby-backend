namespace RentNearBy.Core.DTOs.Social;

public class OfficialChatMessageDto
{
    public long Seq { get; set; }
    public string Body { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsWelcome { get; set; }
}

public class OfficialChatPageDto
{
    public List<OfficialChatMessageDto> Items { get; set; } = [];
    public bool HasMore { get; set; }
    public long LastReadSeq { get; set; }
    public bool Muted { get; set; }
    public long? MaxSeq { get; set; }
}

public class OfficialChatReadRequest
{
    public long Seq { get; set; }
}

public class OfficialChatMuteRequest
{
    public bool Muted { get; set; }
}

public class OfficialChatSendRequest
{
    public string Body { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }
    public bool PushEnabled { get; set; }
}

public class OfficialChatWelcomeRequest
{
    public string Body { get; set; } = string.Empty;
}

public class OfficialChatAdminItemDto
{
    public Guid Id { get; set; }
    public long Seq { get; set; }
    public string Body { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsWelcome { get; set; }
    public bool PushSent { get; set; }
    public int RecipientsAtSend { get; set; }
    public int ReadCount { get; set; }
    public string? SentBy { get; set; }
}

public class OfficialChatWelcomeDto
{
    public Guid Id { get; set; }
    public string Body { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public class OfficialChatAdminPageDto
{
    public List<OfficialChatAdminItemDto> Items { get; set; } = [];
    public long? NextBeforeSeq { get; set; }
}
