namespace RentNearBy.Core.Models;

// The admin-editable part of the unsafe photo check (table PhotoSafetySettings). One place for the defaults and the allowed range.
public static class PhotoSafetyRules
{
    public const bool DefaultEnabled = true;
    // A photo is refused when P(medium) + P(high) is this much or more.
    public const double DefaultThreshold = 0.40;
    // Outside this range the check refuses almost every picture or almost none.
    public const double MinThreshold = 0.05;
    public const double MaxThreshold = 0.95;
    public const int ReasonMaxLength = 500;
}
