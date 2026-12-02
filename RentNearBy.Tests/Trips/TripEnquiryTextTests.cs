using System.Text.Json;

namespace RentNearBy.Tests.Trips;

// 07 D13: the stay ask text the host reads, word for word with the mock (14h, 14j). Every stay rebuild (split, shrink,
// replace) goes through Build, which now writes the same text and follows the nights.
public class TripEnquiryTextTests
{
    private static readonly DateOnly In = new(2026, 12, 6);
    private static readonly DateOnly Out = new(2026, 12, 8);

    private static TripEnquiryContext Ctx(int adults = 2, int kids = 1, string city = "Nainital", List<string>? places = null) => new()
    {
        City = city, Adults = adults, Kids = kids, Places = places,
    };

    [Fact]
    public void Mock_14h_text_without_places()
        => Assert.Equal("We are 2 adults and 1 child. Check-in Dec 6, check-out Dec 8 (2 nights) in Nainital.",
            TripEnquiryText.BuildStay(Ctx(), In, Out));

    [Fact]
    public void Mock_14j_text_with_places()
        => Assert.Equal(
            "We are 2 adults and 1 child. Check-in Dec 6, check-out Dec 8 (2 nights) in Nainital. Places we plan to visit: Naini Lake, Snow View Point.",
            TripEnquiryText.BuildStay(Ctx(places: ["Naini Lake", "Snow View Point"]), In, Out));

    [Fact]
    public void Singular_and_plural_words()
    {
        Assert.Equal("We are 1 adult. Check-in Dec 6, check-out Dec 7 (1 night) in Nainital.", TripEnquiryText.BuildStay(Ctx(1, 0), In, In.AddDays(1)));
        Assert.Equal("We are 3 adults and 2 children. Check-in Dec 6, check-out Dec 8 (2 nights) in Nainital.", TripEnquiryText.BuildStay(Ctx(3, 2), In, Out));
    }

    [Fact]
    public void More_than_eight_places_end_with_a_count()
    {
        var places = Enumerable.Range(1, 11).Select(i => $"P{i}").ToList();
        Assert.EndsWith("Places we plan to visit: P1, P2, P3, P4, P5, P6, P7, P8 +3 more.", TripEnquiryText.BuildStay(Ctx(places: places), In, Out));
        Assert.DoesNotContain("more", TripEnquiryText.BuildStay(Ctx(places: places.Take(8).ToList()), In, Out));
    }

    [Fact]
    public void A_missing_city_drops_the_in_part()
        => Assert.Equal("We are 2 adults and 1 child. Check-in Dec 6, check-out Dec 8 (2 nights).", TripEnquiryText.BuildStay(Ctx(city: ""), In, Out));

    [Fact]
    public void Build_of_a_rebuild_follows_the_nights()
    {
        var ctx = Ctx();
        var text = TripEnquiryText.Build(ctx, In, In.AddDays(1), allNights: false);
        Assert.Equal(1, ctx.Nights);
        Assert.Contains("(1 night)", text);
    }

    [Fact]
    public void Stay_context_json_has_nights_and_places_and_no_days_or_city_fields()
    {
        var ctx = Ctx(places: ["Naini Lake"]);
        ctx.Nights = 2;
        var json = JsonSerializer.Serialize(ctx, TripJson.Options);
        Assert.Contains("\"nights\":2", json);
        Assert.Contains("\"places\":[\"Naini Lake\"]", json);
        Assert.DoesNotContain("cityIndex", json);
        Assert.DoesNotContain("tripDayCount", json);
    }

    [Fact]
    public void Clean_removes_urls_control_characters_and_extra_spaces()
    {
        Assert.Equal("Hello world ok", TripTextSafety.Clean("  Hello\u0007  world https://evil.com/x  www.bad.com ok "));
        Assert.Equal("see now", TripTextSafety.Clean("see http://x.com/a now"));
        Assert.Equal("ab", TripTextSafety.Clean("a\u0000b"));
    }

    [Fact]
    public void Clean_cuts_to_80_characters()
    {
        Assert.Equal(80, TripTextSafety.Clean(new string('a', 200)).Length);
        Assert.Equal(79, TripTextSafety.Clean(new string('a', 79)).Length);
    }

    [Fact]
    public void Clean_handles_null_and_blank()
    {
        Assert.True(string.IsNullOrEmpty(TripTextSafety.Clean(null)));
        Assert.True(string.IsNullOrEmpty(TripTextSafety.Clean("   ")));
    }
}
