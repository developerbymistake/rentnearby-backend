namespace RentNearBy.Core.DTOs.Responses;

// One traveller-facing taxi photo; the first one in the list is the cover (also in DisplayPhotoUrl).
public class TaxiPhotoDto
{
    public Guid Id { get; set; }
    public string Url { get; set; } = string.Empty;
}
