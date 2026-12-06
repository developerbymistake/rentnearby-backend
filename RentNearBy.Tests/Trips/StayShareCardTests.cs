using RentNearBy.Core.Models;

namespace RentNearBy.Tests.Trips;

// The owner's UPI ID and WhatsApp number shared on an enquiry card: no amount, no status, server-written payload.
public class StayShareCardRulesTests
{
    [Fact]
    public void Payload_has_only_the_four_keys()
    {
        var p = StayShareRules.Payload(" Lake View ", " host@upi ", "9876543210")!;
        Assert.Equal(new[] { "stayName", "text", "upiId", "whatsApp" }, p.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("Lake View", p["stayName"]);
        Assert.Equal("host@upi", p["upiId"]);
        Assert.Equal("9876543210", p["whatsApp"]);
        Assert.Equal(StayShareRules.FallbackText, p["text"]);
    }

    [Fact]
    public void Payload_leaves_out_missing_fields_and_is_null_when_nothing_is_set()
    {
        var upiOnly = StayShareRules.Payload("Stay", "host@upi", "  ")!;
        Assert.False(upiOnly.ContainsKey("whatsApp"));
        var waOnly = StayShareRules.Payload(null, null, "9876543210")!;
        Assert.False(waOnly.ContainsKey("upiId"));
        Assert.False(waOnly.ContainsKey("stayName"));
        Assert.Null(StayShareRules.Payload("Stay", null, ""));
    }

    [Theory]
    [InlineData("name@bank", true)]
    [InlineData("first.last-1@okaxis", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("name", false)]
    [InlineData("@bank", false)]
    [InlineData("a@b", false)]
    [InlineData("na me@bank", false)]
    [InlineData("name@bank1", false)]
    public void IsValidUpi_vectors(string? upi, bool ok) => Assert.Equal(ok, StayShareRules.IsValidUpi(upi));

    [Fact]
    public void IsValidUpi_length_limits()
    {
        Assert.False(StayShareRules.IsValidUpi(new string('a', 50) + "@" + new string('b', 10)));
        Assert.True(StayShareRules.IsValidUpi(new string('a', 49) + "@" + new string('b', 10)));
    }
}
