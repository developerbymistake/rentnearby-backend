namespace RentNearBy.Core.Entities;

// Photos the safety check judged on one day (India date), and how many of them it refused.
public class PhotoSafetyDay
{
    public DateOnly Day { get; set; }
    public int Checked { get; set; }
    public int Refused { get; set; }
}
