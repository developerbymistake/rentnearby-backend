using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.People;

namespace RentNearBy.Core.DTOs.Outings;

// Wire DTOs of Explore and What's Happening. JSON is camelCase. An empty list = the app hides the section.

// A city with live public plans, or a popular city of the catalog (then activePlans may be 0). imageUrl / coverUrl come
// from the catalog.
public class DestinationDto
{
    public long CityKey { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? State { get; set; }
    public string? ImageUrl { get; set; }
    public string? CoverUrl { get; set; }
    public int ActivePlans { get; set; }
    // Server side only: the Explore home rail never cuts a popular city.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Popular { get; set; }
}

// The district a What's Happening answer shows. The only place a district id leaves the server: it names a place, not a person.
public class DistrictRefDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

// GET /trips/explore. travellers = 0 or 4..10 people. latestEvents = the newest created public events from anywhere (at most 5).
public class ExploreHomeDto
{
    public IReadOnlyList<PersonCardDto> Travellers { get; set; } = [];
    public IReadOnlyList<OutingCardDto> Trending { get; set; } = [];
    public IReadOnlyList<OutingCardDto> LatestEvents { get; set; } = [];
    public IReadOnlyList<OutingCardDto> Upcoming { get; set; } = [];
    public IReadOnlyList<DestinationDto> Destinations { get; set; } = [];
}

// GET /trips/destinations.
public class DestinationsDto
{
    public IReadOnlyList<DestinationDto> Items { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; set; }
}

// GET /trips/happening. district null = the city lies in no active district (people and events are then empty).
// own false = another district than the viewer's (teleport).
public class HappeningDto
{
    public DistrictRefDto? District { get; set; }
    public bool Own { get; set; }
    public NearPeopleDto People { get; set; } = new();
    public PageDto<OutingCardDto> Events { get; set; } = new();
}
