using System.Text.Json.Serialization;
using RentNearBy.Core.DTOs.Outings;

namespace RentNearBy.Core.DTOs.Social;

// One view. A free caller gets viewedAt ONLY: no id, name or photo (the blur is the absence of data, never a client effect).
public class ProfileViewItemDto
{
    public DateTime ViewedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PersonLiteDto? Person { get; set; }
}

// GET /social/profile-views?cursor. count = views of the last 30 days; plus = the caller holds SeekerProfileViews.
public class ProfileViewsDto
{
    public int Count { get; set; }
    public bool Plus { get; set; }
    public IReadOnlyList<ProfileViewItemDto> Items { get; set; } = [];
    public string? NextCursor { get; set; }
}
