namespace RentNearBy.Core.Entities.Buddy;

// An expense a member paid and asks the owner to add. Never part of totals or the ledger.
public class TripExpenseRequest
{
    public Guid Id { get; set; }
    public Guid TripId { get; set; }
    public Guid RequesterId { get; set; }
    public int Amount { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public short DayNumber { get; set; }
    public string SplitMode { get; set; } = string.Empty;
    public string SharesJson { get; set; } = "[]";
    public string? Note { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? RejectReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
}
