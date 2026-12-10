namespace RentNearBy.Core.Entities;

// One row (Id = SingletonId). No row = the defaults of PhotoSafetyRules.
public class PhotoSafetySetting
{
    public const int SingletonId = 1;

    public int Id { get; set; }
    public bool Enabled { get; set; }
    public double Threshold { get; set; }
    public Guid? UpdatedByAdminId { get; set; }
    public Admin? UpdatedByAdmin { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? Reason { get; set; }
}
