using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// 07 D5: places come from the stored plan (never the body), only when the traveller shares them; manual days go under their
// date; names are cleaned and cut; at most 20.
public class TaxiSnapshotPlacesTests
{
    private static OutingPlace P(string name, int? day = null) => new(Guid.NewGuid().ToString("N"), name, "spot", 29.3, 79.4, null, day);

    [Fact]
    public void Share_off_sends_no_place()
    {
        var s = TaxiTripSnapshot.Build(TaxiTripSnapshotTests.Input(places: null));
        Assert.Empty(s.Places);
        Assert.All(s.Days, d => Assert.Empty(d.Places));
        Assert.Equal(0, s.PlacesShared);
    }

    [Fact]
    public void Places_without_days_are_one_flat_list()
    {
        var s = TaxiTripSnapshot.Build(TaxiTripSnapshotTests.Input(new OutingPlaces([P("Naini Lake"), P("Snow View Point")], false)));
        Assert.Equal(["Naini Lake", "Snow View Point"], s.Places);
        Assert.All(s.Days, d => Assert.Empty(d.Places));
        Assert.Equal(2, s.PlacesShared);
    }

    [Fact]
    public void Manual_days_go_under_their_date_and_the_rest_stay_flat()
    {
        var s = TaxiTripSnapshot.Build(TaxiTripSnapshotTests.Input(new OutingPlaces([P("Naini Lake", 1), P("Tiffin Top", 2), P("Mall Road")], true)));
        Assert.Equal(["Naini Lake"], s.Days[0].Places);
        Assert.Equal(["Tiffin Top"], s.Days[1].Places);
        Assert.Empty(s.Days[2].Places);
        Assert.Equal(["Mall Road"], s.Places);
        Assert.Equal(3, s.PlacesShared);
    }

    [Fact]
    public void At_most_twenty_places_are_sent()
    {
        var many = Enumerable.Range(1, 30).Select(i => P($"Place {i}")).ToList();
        var s = TaxiTripSnapshot.Build(TaxiTripSnapshotTests.Input(new OutingPlaces(many, false)));
        Assert.Equal(TaxiTripSnapshot.MaxPlaces, s.Places.Count);
        Assert.Equal("Place 20", s.Places[^1]);
    }

    [Fact]
    public void Names_are_cleaned_cut_and_blank_ones_left_out()
    {
        var s = TaxiTripSnapshot.Build(TaxiTripSnapshotTests.Input(new OutingPlaces(
            [P("  Naini\nLake  "), P("   "), P("see www.example.com now"), P(new string('x', 90))], false)));
        Assert.Equal("Naini Lake", s.Places[0]);
        Assert.Equal("see now", s.Places[1]);
        Assert.Equal(TaxiTripSnapshot.MaxPlaceLength, s.Places[2].Length);
        Assert.Equal(3, s.Places.Count);
    }
}
