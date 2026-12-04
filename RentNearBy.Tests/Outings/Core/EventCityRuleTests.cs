using RentNearBy.Api.Handlers;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;
using static RentNearBy.Tests.Support.Outings.EventDistrictFakes;

namespace RentNearBy.Tests.Outings.Core;

// The venue of an event is a live catalog city inside the district of the device point.
public class EventCityRuleTests
{
    private const double Lat = 29.3919, Lng = 79.4542;

    [Fact]
    public async Task The_list_is_every_catalog_city_inside_the_district_with_or_without_spots()
    {
        var answer = await Rule().OfPointAsync(Lat, Lng);
        Assert.True(answer.Available);
        Assert.Equal("Nainital", answer.District!.Name);
        Assert.Equal([Haldwani, FakeCityCatalog.Nainital], answer.District.Cities.Select(c => c.CityKey));

        var dto = TripHandlers.DistrictCitiesOf(answer);
        Assert.Equal("Nainital", dto.District);
        Assert.Equal(["Haldwani", "Nainital"], dto.Items.Select(c => c.Name));
    }

    [Fact]
    public async Task A_point_in_no_district_has_no_city()
    {
        var answer = await Rule().OfPointAsync(10, 10);
        Assert.True(answer.Available);
        Assert.Null(answer.District);
        var dto = TripHandlers.DistrictCitiesOf(answer);
        Assert.Null(dto.District);
        Assert.Empty(dto.Items);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await Rule().CheckAsync(10, 10, FakeCityCatalog.Nainital)).Error);
    }

    [Fact]
    public async Task A_city_inside_the_district_passes_and_one_outside_it_is_refused()
    {
        var rule = Rule();
        var inside = await rule.CheckAsync(Lat, Lng, Haldwani);
        Assert.Null(inside.Error);
        Assert.Equal("Haldwani", inside.City!.Name);
        Assert.Equal(NainitalDistrict, inside.DistrictId);

        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await rule.CheckAsync(Lat, Lng, FakeCityCatalog.Almora)).Error);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await rule.CheckAsync(Lat, Lng, 999)).Error);
    }

    [Fact]
    public async Task No_catalog_is_never_guessed()
    {
        var rule = Rule(catalog: false);
        Assert.False((await rule.OfPointAsync(Lat, Lng)).Available);
        Assert.Equal(SocialErrorTypes.CityCatalogUnavailable, (await rule.CheckAsync(Lat, Lng, Haldwani)).Error);
    }

    [Fact]
    public async Task The_cities_of_a_district_are_worked_out_once()
    {
        var districts = new EventDistrictFakes.Districts();
        var rule = Rule(districts);
        await rule.OfPointAsync(Lat, Lng);
        await rule.CheckAsync(29.22, 79.51, Haldwani);
        Assert.Equal(1, districts.Finds);
    }
}
