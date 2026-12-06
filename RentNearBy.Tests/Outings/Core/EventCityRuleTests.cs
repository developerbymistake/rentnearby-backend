using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;
using static RentNearBy.Tests.Support.Outings.EventDistrictFakes;

namespace RentNearBy.Tests.Outings.Core;

// The venue of an event is a Backend city of the district of the device point, keyed with the common (Atlas) key.
public class EventCityRuleTests
{
    private const double Lat = 29.3919, Lng = 79.4542;

    [Fact]
    public async Task The_list_is_every_keyed_backend_city_of_the_district_by_name()
    {
        var answer = await Rule().OfPointAsync(Lat, Lng);
        Assert.Equal("Nainital", answer.District!.Name);
        Assert.Equal([Haldwani, FakeCityCatalog.Nainital], answer.District.Cities.Select(c => c.CityKey));

        var dto = TripHandlers.DistrictCitiesOf(answer);
        Assert.Equal("Nainital", dto.District);
        Assert.Equal(["Haldwani", "Nainital"], dto.Items.Select(c => c.Name));
        var first = dto.Items[0];
        Assert.Equal(("Nainital", "Uttarakhand", 29.22, 79.51), (first.DistrictName, first.StateName, first.Latitude, first.Longitude));
    }

    [Fact]
    public void A_backend_key_maps_to_the_common_key_of_the_same_row_and_a_keyless_row_has_none()
    {
        Assert.Equal(210000001L, EventCityKeys.Common(110000001L));
        Assert.Equal(210182731L, EventCityKeys.Common(110182731L));
        Assert.Null(EventCityKeys.Common(0));
        Assert.Null(EventCityKeys.Common(110000000L));
        Assert.Null(EventCityKeys.Common(210000001L));
        Assert.Equal(FakeCityCatalog.Nainital, EventCityKeys.Common(Seed(FakeCityCatalog.Nainital)));
    }

    [Fact]
    public async Task A_city_without_a_seed_key_is_not_listed_and_cannot_be_picked()
    {
        var rule = Rule();
        var answer = await rule.OfPointAsync(Lat, Lng);
        Assert.DoesNotContain(answer.District!.Cities, c => c.Name == "Admin village");
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await rule.CheckAsync(Lat, Lng, AdminCityKey)).Error);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await rule.CheckAsync(Lat, Lng, Seed(Haldwani))).Error);
    }

    [Fact]
    public async Task A_point_in_no_district_has_no_city_and_is_never_replaced_by_another_district()
    {
        var answer = await Rule().OfPointAsync(10, 10);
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
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await rule.CheckAsync(Lat, Lng, 0)).Error);
    }

    [Fact]
    public async Task The_other_district_only_accepts_its_own_cities()
    {
        var rule = Rule();
        var almora = await rule.CheckAsync(29.6, 79.7, FakeCityCatalog.Almora);
        Assert.Null(almora.Error);
        Assert.Equal(AlmoraDistrict, almora.DistrictId);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await rule.CheckAsync(29.6, 79.7, Haldwani)).Error);
    }

    [Fact]
    public void A_common_key_maps_back_to_the_backend_key_of_the_same_row()
    {
        Assert.Equal(CityKeys.First + 5, EventCityKeys.BackendKey(EventCityKeys.Common(CityKeys.First + 5)!.Value));
        Assert.Null(EventCityKeys.BackendKey(CityKeys.First + 5));
    }

    [Fact]
    public async Task No_atlas_catalog_is_needed()
    {
        var rule = Rule();
        Assert.Null((await rule.CheckAsync(Lat, Lng, Haldwani)).Error);
    }

    [Fact]
    public async Task An_inactive_district_has_no_city()
    {
        var districts = new EventDistrictFakes.Districts();
        districts.Inactive.Add(NainitalDistrict);
        var rule = Rule(districts);
        Assert.Null((await rule.OfPointAsync(Lat, Lng)).District);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await rule.CheckAsync(Lat, Lng, Haldwani)).Error);
    }

    [Fact]
    public async Task The_cities_of_a_district_are_read_once_until_the_ttl_ends()
    {
        var districts = new EventDistrictFakes.Districts();
        var clock = new FakeTime(DateTimeOffset.Parse("2026-12-06T10:00:00Z"));
        var rule = Rule(districts, clock);
        await rule.OfPointAsync(Lat, Lng);
        await rule.CheckAsync(29.22, 79.51, Haldwani);
        Assert.Equal(1, districts.Lists);
        clock.Now += EventDistrictCache.Ttl + TimeSpan.FromSeconds(1);
        await rule.OfPointAsync(Lat, Lng);
        Assert.Equal(2, districts.Lists);
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
