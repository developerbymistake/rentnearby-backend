using System.Text.Json.Serialization;
using RentNearBy.Core.DTOs.Outings;

namespace RentNearBy.Core.DTOs.People;

// Wire DTOs of every people list (Recommended Travellers, People Near You, People going). JSON is camelCase.
// A person who is locked for the viewer is NEVER one of these: a locked answer carries a count only (lockedCount).
// Never in any of these: a trip id, a district, coordinates, a distance, phone, email, birth date.

// A person card. cardPhotoUrl = the portrait thumb (CloudinaryThumb.PersonCard). username is always absent in a list.
// age is on the wire and never drawn on a card.
public class PersonCardDto : PersonLiteDto
{
    public string? CardPhotoUrl { get; set; }
}

// GET /trips/people: the card + the dates of the person's earliest matching plan. No link to that plan.
public class PersonGoingDto : PersonCardDto
{
    public OutingWhenDto When { get; set; } = new();
}

// GET /trips/people. Switch off: the first few people + lockedCount (how many more, capped) and never a cursor.
public class PeopleGoingDto
{
    public IReadOnlyList<PersonGoingDto> Items { get; set; } = [];
    public int LockedCount { get; set; }
    public string? NextCursor { get; set; }
}

public class FriendExploreDto
{
    public IReadOnlyList<PersonCardDto> Items { get; set; } = [];
    public int LockedCount { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; set; }
}

// The People Near You block. state "open": items (up to 10) and more; state "locked": items empty, lockedCount only.
public class NearPeopleDto
{
    public string State { get; set; } = string.Empty;
    public IReadOnlyList<PersonCardDto> Items { get; set; } = [];
    public int LockedCount { get; set; }
    public bool More { get; set; }
}
