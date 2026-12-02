namespace RentNearBy.Tests.Trips;

public class TripCacheKeysTests
{
    [Fact]
    public void Spots_Key()
        => Assert.Equal("trip:spots3:110000001", TripCacheKeys.Spots(110000001L));

    [Fact]
    public void Stale_Key()
        => Assert.Equal("trip:spots3:110000001:stale", TripCacheKeys.Stale(110000001L));

    [Fact]
    public void Lock_Key()
        => Assert.Equal("trip:spots3:110000001:lock", TripCacheKeys.Lock(110000001L));

    [Fact]
    public void Legacy_Keys()
    {
        Assert.Equal("trip:spots2:110000001", TripCacheKeys.Legacy(110000001L));
        Assert.Equal("trip:spots2:110000001:stale", TripCacheKeys.LegacyStale(110000001L));
    }
}
