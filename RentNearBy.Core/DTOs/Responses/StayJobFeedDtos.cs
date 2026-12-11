namespace RentNearBy.Core.DTOs.Responses;

// Nearby Jobs feed item. CityKey and CityName: nearest live Atlas city to the stay (null = no city, district name only).
public class StayJobFeedItemDto : StayJobSummaryDto
{
    public string? StateName { get; set; }
    public long? CityKey { get; set; }
    public double DistanceKm { get; set; }
    public string LabelKey { get; set; } = "far";
    public bool IsNear { get; set; }
}
