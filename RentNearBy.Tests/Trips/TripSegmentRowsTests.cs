namespace RentNearBy.Tests.Trips;

public class TripSegmentRowsTests
{
    private static readonly Guid JourneyA = Guid.Parse("dddddddd-0000-0000-0000-00000000000a");
    private static readonly Guid JourneyB = Guid.Parse("dddddddd-0000-0000-0000-00000000000b");


    private static TripEnquiry Row(Guid? tripId, short? day, Guid? journeyId = null, int car = 1) => new()
    {
        Id = Guid.NewGuid(),
        TripId = tripId,
        Kind = TripEnquiryKinds.Taxi,
        Status = TripEnquiryStatuses.Asked,
        Day = day,
        ContextJson = journeyId is { } id ? $$"""{"journeyId":"{{id}}","legIndex":{{car}}}""" : """{"city":"Haridwar"}""",
    };

    [Fact]
    public void A_rate_clear_reaches_local_leads_only()
    {
        var trip = Guid.NewGuid();
        var isLocal = TripSegmentRows.LocalTaxi.Compile();
        Assert.True(isLocal(Row(trip, null)));
        Assert.False(isLocal(Row(trip, 3, JourneyA)));
        Assert.False(isLocal(Row(null, null, JourneyA)));
        var stay = Row(trip, null);
        stay.Kind = TripEnquiryKinds.Stay;
        Assert.False(isLocal(stay));
    }


}
