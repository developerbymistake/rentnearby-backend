namespace RentNearBy.Core.Entities;

public class ListingReport
{
    public Guid Id { get; set; }
    public Guid ListingId { get; set; }
    public string ListingType { get; set; } = string.Empty; // "Stay" | "Taxi" | "TripEnquiry" | "User" | "Plan" | "Event" | "Message"

    public Guid ReporterUserId { get; set; }
    public string ReporterName { get; set; } = string.Empty;
    public string ReporterMobile { get; set; } = string.Empty;

    public Guid ReportedUserId { get; set; }
    public string ReportedName { get; set; } = string.Empty;
    public string ReportedMobile { get; set; } = string.Empty;

    public Guid ReasonId { get; set; }
    public ReportReason? Reason { get; set; }

    public string Details { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending"; // "Pending" | "Resolved"
    public string? ResolutionAction { get; set; } // "PostDeactivated" | "PostDeleted" | "AccountDeactivated" | "Resolved" | "AutoResolvedByOwner"

    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public Guid? ResolvedByAdminId { get; set; }
    public Admin? ResolvedByAdmin { get; set; }

    public Guid? TripEnquiryId { get; set; }

    public string? ReportedUsername { get; set; }
    public string? Context { get; set; }
    // ListingType Message: the reported message's seq in the room (ListingId = room id).
    public long? MessageSeq { get; set; }
}
