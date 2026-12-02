using System.Text;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Core;

// The signed placeRef of an event venue (ARCHITECTURE 5.6): forged, expired, other city, and the own-city rule.
public class EventPlaceRefTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);
    private const long Nainital = 210000001, Almora = 210000002;

    private static OutingPlaceRef Refs(string key = "0123456789abcdef0123456789abcdef") => new(Encoding.UTF8.GetBytes(key));

    private static VerifiedPlace Spot(long city = Nainital, string name = "Tallital Boat Club")
        => new(VerifiedPlace.SourceSpot, "boat-club", city, name, "Mall Road, Nainital", 29.3803, 79.4636, default);

    [Fact]
    public void Issued_ref_reads_back_with_the_same_place()
    {
        var refs = Refs();
        var token = refs.Issue(Spot(), Now);
        var place = refs.TryRead(token, Nainital, Now.AddMinutes(10));
        Assert.NotNull(place);
        Assert.Equal("Tallital Boat Club", place!.Name);
        Assert.Equal("spot:boat-club", place.StoredRef);
        Assert.Equal(29.3803, place.Latitude);
        Assert.Equal(Now + OutingLimits.PlaceRefLife, place.ExpiresAt);
    }

    [Fact]
    public void A_name_with_separators_and_pipes_survives()
    {
        var refs = Refs();
        var token = refs.Issue(Spot(name: "Cafe | Lake \u001f view"), Now);
        Assert.Equal("Cafe | Lake   view", refs.TryRead(token, Nainital, Now)!.Name);
    }

    [Fact]
    public void Expired_ref_is_refused()
    {
        var refs = Refs();
        var token = refs.Issue(Spot(), Now);
        Assert.Null(refs.TryRead(token, Nainital, Now + OutingLimits.PlaceRefLife + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Ref_of_another_city_is_refused_by_TryRead_but_known_to_the_create_path()
    {
        var refs = Refs();
        var token = refs.Issue(Spot(Almora), Now);
        Assert.Null(refs.TryRead(token, Nainital, Now));
        Assert.Equal(Almora, refs.TryReadAnyCity(token, Now)!.CityKey);
    }

    [Fact]
    public void Forged_or_tampered_refs_are_refused()
    {
        var token = Refs().Issue(Spot(), Now);
        Assert.Null(Refs("another-key-another-key-another-key!").TryRead(token, Nainital, Now));
        var tampered = token[..5] + (token[5] == 'A' ? "B" : "A") + token[6..];
        Assert.Null(Refs().TryRead(tampered, Nainital, Now));
        Assert.Null(Refs().TryRead("not-a-ref", Nainital, Now));
        Assert.Null(Refs().TryRead(null, Nainital, Now));
        Assert.Null(Refs().TryRead(new string('a', 3000), Nainital, Now));
    }

    private static TripCityInfo City(long key) => new() { CityKey = key, Name = "Nainital", StateName = "Uttarakhand" };

    [Fact]
    public void Own_city_rule_needs_the_device_and_the_venue_in_the_same_city()
    {
        var ok = EventCityRule.Decide(new CityPin(true, City(Nainital)), Spot());
        Assert.Null(ok.Error);
        Assert.Equal(Nainital, ok.City!.CityKey);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, EventCityRule.Decide(new CityPin(true, City(Almora)), Spot()).Error);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, EventCityRule.Decide(new CityPin(true, null), Spot()).Error);
        Assert.Equal(SocialErrorTypes.CityCatalogUnavailable, EventCityRule.Decide(new CityPin(false, null), Spot()).Error);
    }

    [Fact]
    public void Venue_change_accepts_only_a_ref_of_the_outing_city()
    {
        var refs = Refs();
        var rule = new EventCityRule(new NoResolver(), refs);
        Assert.Null(rule.VenueChangeError(refs.Issue(Spot(), Now), Nainital, Now, out var place));
        Assert.NotNull(place);
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, rule.VenueChangeError(refs.Issue(Spot(Almora), Now), Nainital, Now, out place));
        Assert.Null(place);
        Assert.Equal(SocialErrorTypes.PlaceRefInvalid, rule.VenueChangeError("forged", Nainital, Now, out _));
    }

    [Fact]
    public void Resolve_pick_must_lie_in_the_asked_city()
    {
        Assert.Null(RentNearBy.Api.Handlers.Trips.TripPlaceRefHandlers.CityError(new CityPin(true, City(Nainital)), Nainital));
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity,
            RentNearBy.Api.Handlers.Trips.TripPlaceRefHandlers.CityError(new CityPin(true, City(Almora)), Nainital));
        Assert.Equal(SocialErrorTypes.CityCatalogUnavailable,
            RentNearBy.Api.Handlers.Trips.TripPlaceRefHandlers.CityError(new CityPin(false, null), Nainital));
    }

    // SEC-10: the fold ignores emoji and non-Latin letters, so the typed text never becomes the venue name.
    [Fact]
    public void Typed_venue_text_never_reaches_the_ref_only_the_verified_source_name_does()
    {
        var typed = "Cafe Mocha गलत";
        var body = new PhotonPlaceVerifier.PhotonResponse
        {
            Features =
            [
                new PhotonPlaceVerifier.PhotonFeature
                {
                    Geometry = new PhotonPlaceVerifier.PhotonGeometry { Coordinates = [79.4636, 29.3803] },
                    Properties = new PhotonPlaceVerifier.PhotonProperties { Name = "Cafe Mocha", OsmType = "N", OsmId = 7 },
                },
            ],
        };
        var check = PhotonPlaceVerifier.Match(body, typed, 29.3803, 79.4636);
        Assert.Equal(PhotonVerifyStatus.Verified, check.Status);
        Assert.Equal("Cafe Mocha", check.Name);

        Assert.Equal("Cafe Mocha", RentNearBy.Api.Handlers.Trips.TripPlaceRefHandlers.VenueName(typed, check.Name));
        // The typed text stands in only when the source name is unusable, and only when the fold kept every character.
        Assert.Null(RentNearBy.Api.Handlers.Trips.TripPlaceRefHandlers.VenueName(typed, null));
        Assert.Equal("Cafe Mocha", RentNearBy.Api.Handlers.Trips.TripPlaceRefHandlers.VenueName("Cafe Mocha", "\U0001F600"));

        Assert.Equal(PlainText.ReasonEmoji, PlainText.CleanStrict("Cafe Mocha \U0001F600").Error);
        var token = Refs().Issue(new VerifiedPlace(VerifiedPlace.SourceSearch, "N7", Nainital,
            RentNearBy.Api.Handlers.Trips.TripPlaceRefHandlers.VenueName(typed, check.Name)!, "Mall Road", 29.3803, 79.4636, default), Now);
        Assert.Equal("Cafe Mocha", Refs().TryRead(token, Nainital, Now)!.Name);
    }

    private sealed class NoResolver : ICityResolver
    {
        public double BoxKm => 0;
        public Task<CityPin> ResolveAsync(double lat, double lng) => Task.FromResult(new CityPin(false, null));
        public Task<CityPin> FindAsync(long cityKey) => Task.FromResult(new CityPin(false, null));
        public Task<IReadOnlyList<T>> FilterAsync<T>(IEnumerable<T> items, Func<T, (double Lat, double Lng)?> point, long cityKey)
            => Task.FromResult<IReadOnlyList<T>>([]);
        public Task WarmAsync(double lat, double lng) => Task.CompletedTask;
    }
}
