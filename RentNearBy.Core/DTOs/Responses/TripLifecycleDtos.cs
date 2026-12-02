namespace RentNearBy.Core.DTOs.Responses;

public class TripListCountsDto
{
    public int Upcoming { get; set; }
    public int Completed { get; set; }
}

public class TripProblemResultDto
{
    public Guid ProblemId { get; set; }
    // The failed row (new when a multi-night booking was split, else the whole row).
    public TripEnquiryDto? Enquiry { get; set; }
    // The shrunk original that keeps the nights already used; null when the whole row failed.
    public TripEnquiryDto? KeptEnquiry { get; set; }
    public bool Marked { get; set; }
}
