namespace RentNearBy.Core.Entities;

public class UserPhoto
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public short Position { get; set; }
    public string PhotoUrl { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    // A verified user's photo that was not yet compared with the verified face.
    public bool FaceRecheckDue { get; set; }
}
