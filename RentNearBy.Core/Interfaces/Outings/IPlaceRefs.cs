namespace RentNearBy.Core.Interfaces.Outings;

// A venue the server verified. Source "spot" = an Atlas spot of that city; "search" = a search pick verified server-side.
public sealed record VerifiedPlace(
    string Source, string? SourceId, long CityKey, string Name, string Detail, double Latitude, double Longitude, DateTime ExpiresAt)
{
    public const string SourceSpot = "spot";
    public const string SourceSearch = "search";

    // The value stored in Trips.PlaceRef (never the signed token).
    public string StoredRef => SourceId is null ? Source : $"{Source}:{SourceId}";
}

// The signed placeRef of an event venue: base64url(source|cityKey|name|detail|lat|lng|exp) + HMAC-SHA256
// (key Outings:PlaceRefKey, life OutingLimits.PlaceRefMinutes). The server never accepts a raw place name or pin.
public interface IPlaceRefs
{
    // The token for a place this server just verified. ExpiresAt of the argument is ignored; the answer carries the real one.
    string Issue(VerifiedPlace place, DateTime nowUtc);

    // Null = malformed, forged, expired, or issued for another city: the caller answers 400 PlaceRefInvalid.
    VerifiedPlace? TryRead(string? placeRef, long cityKey, DateTime nowUtc);
}
