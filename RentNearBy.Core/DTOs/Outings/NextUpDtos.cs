using System.Text.Json.Serialization;

namespace RentNearBy.Core.DTOs.Outings;

// GET /trips/next-up, the Home card: the caller's plans and events that start within 15 days, run now, or ended with money
// open. At most 2. A member is absent from the JSON when it does not apply.
public class NextUpDto
{
    // The IST day the answer was built on.
    public DateOnly AsOf { get; set; }
    public IReadOnlyList<NextUpItemDto> Items { get; set; } = [];
}

public class NextUpItemDto
{
    public Guid TripId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CityName { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? StartDate { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? EndDate { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? EventAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DaysLeft { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DayNumber { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalDays { get; set; }
    public int GoingCount { get; set; }
    public string Visibility { get; set; } = string.Empty;
    public IReadOnlyList<NextUpPersonDto> Going { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Former { get; set; }

    // Owner only, and never on an ended row. Nobody sees another person's stay or taxi.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? JoinRequests { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanRequestTaxi { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NextUpPartDto? Stay { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NextUpPartDto? Taxi { get; set; }

    // Ended rows only.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TripMoneyStateDto? Money { get; set; }
}

public class NextUpPersonDto
{
    public Guid UserId { get; set; }
    public string Initial { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PhotoUrl { get; set; }
}

// state: none | asked | offered | booked; source: request | enquiry.
public class NextUpPartDto
{
    public string State { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? EnquiryId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RequestId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }
}
