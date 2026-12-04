namespace RentNearBy.Core.DTOs.Responses;

public class AskItemDto
{
    public int LegIndex { get; set; }
    public Guid TaxiId { get; set; }
    public Guid EnquiryId { get; set; }
    public string Status { get; set; } = string.Empty;
}

public class AskSkippedDto
{
    public int LegIndex { get; set; }
    public Guid TaxiId { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public class AskDriversResultDto
{
    public List<AskItemDto> Items { get; set; } = new();
    public List<AskSkippedDto> Skipped { get; set; } = new();
    public bool VeryShortNotice { get; set; }
    // One entry per requested taxi of the request (ListingId = taxi id).
    public List<TripSendResultDto> Results { get; set; } = new();
}
