using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Services.Outings;

// The own-city rule of an event: the creator's device point (used once, never stored, never logged) and the verified venue
// resolve to the SAME Atlas city. Error = a wire type; City = the event city on success.
public sealed record EventCityAnswer(string? Error, TripCityInfo? City, VerifiedPlace? Place);

public sealed class EventCityRule(ICityResolver resolver, OutingPlaceRef placeRefs)
{
    public async Task<EventCityAnswer> CheckAsync(double deviceLatitude, double deviceLongitude, string? placeRef, DateTime nowUtc)
    {
        var place = placeRefs.TryReadAnyCity(placeRef, nowUtc);
        if (place is null) return new EventCityAnswer(SocialErrorTypes.PlaceRefInvalid, null, null);
        var device = await resolver.ResolveAsync(deviceLatitude, deviceLongitude);
        return Decide(device, place);
    }

    public static EventCityAnswer Decide(CityPin device, VerifiedPlace place)
    {
        if (!device.Available) return new EventCityAnswer(SocialErrorTypes.CityCatalogUnavailable, null, null);
        if (device.City is not { } city || city.CityKey != place.CityKey)
            return new EventCityAnswer(SocialErrorTypes.PlaceOutsideCity, null, null);
        return new EventCityAnswer(null, city, place);
    }

    // A venue change keeps the city (CityKey is immutable): only a ref issued for that city is accepted.
    public string? VenueChangeError(string? placeRef, long cityKey, DateTime nowUtc, out VerifiedPlace? place)
    {
        place = placeRefs.TryReadAnyCity(placeRef, nowUtc);
        if (place is null) return SocialErrorTypes.PlaceRefInvalid;
        if (place.CityKey != cityKey)
        {
            place = null;
            return SocialErrorTypes.PlaceOutsideCity;
        }
        return null;
    }
}
