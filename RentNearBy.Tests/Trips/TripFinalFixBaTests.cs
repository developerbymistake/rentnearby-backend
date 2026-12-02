namespace RentNearBy.Tests.Trips;

public class TripFinalFixBaTests
{

    [Theory]
    [InlineData(TripEnquiryStatuses.ConfirmedByBoth, TripOwnerBuckets.Confirmed)]
    [InlineData(TripEnquiryStatuses.Countered, TripOwnerBuckets.New)]
    [InlineData(TripEnquiryStatuses.Offered, TripOwnerBuckets.Offered)]
    [InlineData(TripEnquiryStatuses.Failed, TripOwnerBuckets.Closed)]
    public void Owner_bucket_maps_status(string status, string bucket)
        => Assert.Equal(bucket, TripOwnerBuckets.Of(status));
}
