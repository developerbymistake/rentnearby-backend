using System.Text;
using System.Text.Json;

namespace RentNearBy.Tests.TripCompaction;

// Trip compaction (Buddy_resume/trip_compaction/SPEC.md): the pure summary builder. Plan versions, malformed and empty plans,
// the 6 spot cap, stays per city, omitted pieces and the 2 KB bound.
public class TripArchiveSummaryBuilderTests
{
    private static readonly DateOnly Start = new(2026, 5, 10);




    private static TripEnquiry Stay(string name, string? city, DateOnly? checkIn = null) => new()
    {
        Id = Guid.NewGuid(), Kind = TripEnquiryKinds.Stay, Status = TripEnquiryStatuses.ConfirmedByBoth, ListingName = name,
        ContextJson = city == null ? "{}" : JsonSerializer.Serialize(new { city }), CheckIn = checkIn ?? Start, CheckOut = (checkIn ?? Start).AddDays(1),
        CreatedAt = DateTime.UtcNow,
    };









}
