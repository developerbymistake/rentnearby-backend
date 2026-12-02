namespace RentNearBy.Core.Entities;

// Table "TripPlaces": the flat place list of a plan. Name, category, point and image are snapshots the server takes from
// the Atlas spot cache, never from a request body. Events have no rows.
public class TripPlace
{
    public Guid Id { get; set; }
    public Guid TripId { get; set; }
    public string SpotId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? ImageUrl { get; set; }
    // Display order 1..60; not unique (a reorder rewrites the whole list under the trip row lock).
    public short Position { get; set; }
    // Manual day label 1..6 inside the exact date range; null = no day.
    public short? DayNumber { get; set; }
    public Guid? AddedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
}
