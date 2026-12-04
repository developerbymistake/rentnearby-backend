namespace RentNearBy.Infrastructure.Services;

public class ReportFiledMessage
{
    public Guid ListingId { get; set; }
    public string ListingType { get; set; } = string.Empty; // "Stay" | "Taxi" | "TripEnquiry"
    public string ReasonName { get; set; } = string.Empty;
    public string ListingTitle { get; set; } = string.Empty;
}
