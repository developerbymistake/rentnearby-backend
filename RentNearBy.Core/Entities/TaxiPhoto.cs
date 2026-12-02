namespace RentNearBy.Core.Entities;

// A photo travellers see (the number-plate proof stays on TaxiListing). The lowest PhotoOrder is the cover;
// TaxiListing.DisplayPhotoUrl/Path always mirror it so every card and feed keeps reading one column.
public class TaxiPhoto
{
    public Guid Id { get; set; }
    public Guid TaxiListingId { get; set; }
    public string PhotoUrl { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int PhotoOrder { get; set; }
    public DateTime UploadedAt { get; set; }
}
