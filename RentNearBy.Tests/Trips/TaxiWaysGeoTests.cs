namespace RentNearBy.Tests.Trips;

public class TaxiWaysGeoTests
{
    [Fact]
    public void Virtual_keys_round_trip_and_carry_my_location()
    {
        var key = TaxiWaysKeys.VirtualKey(30.12345, 78.98765, myLocation: true);
        Assert.Equal("m:30.123:78.988", key);
        Assert.True(TaxiWaysKeys.IsValidKey(key));
        Assert.True(TaxiWaysKeys.TryParseVirtual(key, out var lat, out var lng, out var my));
        Assert.Equal(30.123, lat, 3);
        Assert.Equal(78.988, lng, 3);
        Assert.True(my);
        Assert.False(TaxiWaysKeys.TryParseVirtual("a210000123", out _, out _, out _));
    }

    [Fact]
    public void Plan_and_leg_keys_parse_back()
    {
        Assert.True(TaxiWaysKeys.TryParsePlanKey("p1~a1~charidwar:29.95:78.16~a3", out var places));
        Assert.Equal(new[] { "a1", "charidwar:29.95:78.16", "a3" }, places);
        Assert.False(TaxiWaysKeys.TryParsePlanKey("p1~a1~a2~a3~a4~a5", out _));
        Assert.False(TaxiWaysKeys.TryParsePlanKey("p1~a1~a1", out _));
        Assert.True(TaxiWaysKeys.TryParseLegKey("l1~a1~a2", out var from, out var to));
        Assert.Equal(("a1", "a2"), (from, to));
        Assert.False(TaxiWaysKeys.TryParseLegKey("l1~a1~a1", out _, out _));
    }

    [Fact]
    public void Cluster_key_is_folded_short_and_valid()
    {
        var key = TaxiWaysKeys.PlaceKeyCluster("Śrīnagar Garhwal Bus Stand Main Road", 30.2234, 78.7801);
        Assert.StartsWith("csrinagar_garhwal_bus_sta", key);
        Assert.EndsWith(":30.22:78.78", key);
        Assert.True(TaxiWaysKeys.IsValidKey(key));
    }
}
