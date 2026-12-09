using RentNearBy.Core.Models;

namespace RentNearBy.Core.Entities;

// Table "CloudinaryDeletions": retry list of Cloudinary assets that must go. The row is inserted in the transaction that drops the
// reference; the inline delete runs after commit and sets DoneAt; a sweeper retries rows with DoneAt null and NextAttemptAt due.
public class CloudinaryDeletion
{
    public long Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public string DeliveryType { get; set; } = CloudinaryDeliveryTypes.Upload;
    public string Account { get; set; } = CloudinaryAccounts.Main;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DoneAt { get; set; }
    public string? LastError { get; set; }
}
