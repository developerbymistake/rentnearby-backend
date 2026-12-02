namespace RentNearBy.Core.Entities;

// Table "AdminAuditLog": one row per admin action, written in the same transaction as the action; also one row per
// report-snapshot read and per failed admin login (AdminId null when the account is unknown).
public class AdminAuditLog
{
    public long Id { get; set; }
    public Guid? AdminId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string TargetType { get; set; } = string.Empty;
    public Guid? TargetId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
