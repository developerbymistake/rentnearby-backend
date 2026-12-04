namespace RentNearBy.Tests.Validation;

// Place labels of the taxi ways.
public class TaxiWaysValidatorsTests
{
    [Theory]
    [InlineData("m:29.946:78.164", true, false, "My location")]
    [InlineData("v:29.946:78.164", true, false, "Pickup point")]
    [InlineData("v:29.946:78.164", false, true, "Drop point")]
    [InlineData("a110000001", false, false, "Stop")]
    public void Labels_FallBackByKey(string key, bool start, bool end, string expected)
        => Assert.Equal(expected, TaxiWaysLabels.Of("  ", key, start, end));

    [Fact]
    public void Labels_KeepTypedName()
        => Assert.Equal("Home", TaxiWaysLabels.Of(" Home ", "v:1:2", true, false));
}
