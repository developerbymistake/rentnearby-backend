using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Infrastructure.Services.Outings;

// IPlaceRefs: base64url(payload) "." base64url(HMAC-SHA256(payload)). Payload fields are joined by U+001F, so a place name
// can hold any character. Singleton.
public sealed class OutingPlaceRef : IPlaceRefs
{
    public const string ConfigKey = "Outings:PlaceRefKey";
    public const int MinKeyLength = 32;
    private const string DerivationLabel = "rentnearby.outing-placeref.v1";
    private const char Sep = '\u001f';
    private const int Fields = 8;

    private readonly byte[] _key;

    public OutingPlaceRef(IConfiguration configuration, ILogger<OutingPlaceRef> logger)
    {
        var configured = configuration[ConfigKey];
        if (!string.IsNullOrWhiteSpace(configured) && configured.Trim().Length >= MinKeyLength)
        {
            _key = Encoding.UTF8.GetBytes(configured.Trim());
        }
        else if (configuration["Jwt:Key"] is { Length: > 0 } jwt)
        {
            // Derived, never the JWT key itself: every instance signs alike and a restart keeps refs valid.
            _key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(jwt), Encoding.UTF8.GetBytes(DerivationLabel));
        }
        else
        {
            // Refs live 30 minutes; a key per process only makes a ref issued before a restart invalid (the app picks again).
            _key = RandomNumberGenerator.GetBytes(32);
            logger.LogWarning("outing.placeref.key_missing {Key}", ConfigKey);
        }
    }

    // Tests.
    public OutingPlaceRef(byte[] key) => _key = key;

    public string Issue(VerifiedPlace place, DateTime nowUtc)
    {
        var exp = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc) + OutingLimits.PlaceRefLife).ToUnixTimeSeconds();
        var payload = string.Join(Sep,
            place.Source,
            place.SourceId ?? string.Empty,
            place.CityKey.ToString(CultureInfo.InvariantCulture),
            Clean(place.Name),
            Clean(place.Detail),
            place.Latitude.ToString("R", CultureInfo.InvariantCulture),
            place.Longitude.ToString("R", CultureInfo.InvariantCulture),
            exp.ToString(CultureInfo.InvariantCulture));
        var bytes = Encoding.UTF8.GetBytes(payload);
        return Base64Url(bytes) + "." + Base64Url(Sign(bytes));
    }

    public VerifiedPlace? TryRead(string? placeRef, long cityKey, DateTime nowUtc)
    {
        var place = TryReadAnyCity(placeRef, nowUtc);
        return place is not null && place.CityKey == cityKey ? place : null;
    }

    // A valid, unexpired ref of any city: the create path tells "another city" (422) apart from "forged" (400).
    public VerifiedPlace? TryReadAnyCity(string? placeRef, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(placeRef) || placeRef.Length > 2048) return null;
        var dot = placeRef.IndexOf('.');
        if (dot <= 0 || dot == placeRef.Length - 1) return null;
        if (FromBase64Url(placeRef[..dot]) is not { } bytes || FromBase64Url(placeRef[(dot + 1)..]) is not { } mac) return null;
        if (!CryptographicOperations.FixedTimeEquals(Sign(bytes), mac)) return null;

        string[] f;
        try
        {
            f = Encoding.UTF8.GetString(bytes).Split(Sep);
        }
        catch (ArgumentException)
        {
            return null;
        }
        if (f.Length != Fields) return null;
        if (f[0] is not (VerifiedPlace.SourceSpot or VerifiedPlace.SourceSearch)) return null;
        if (!long.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out var key) || key <= 0) return null;
        if (!double.TryParse(f[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
            || !double.TryParse(f[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var lng)
            || !OutingFields.IsValidCoordinates(lat, lng)) return null;
        if (!long.TryParse(f[7], NumberStyles.None, CultureInfo.InvariantCulture, out var exp)) return null;
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime;
        if (expiresAt <= nowUtc || f[3].Length == 0) return null;
        return new VerifiedPlace(f[0], f[1].Length == 0 ? null : f[1], key, f[3], f[4], lat, lng, expiresAt);
    }

    public static DateTime ExpiresAt(DateTime nowUtc) => DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc) + OutingLimits.PlaceRefLife;

    private static string Clean(string? text) => (text ?? string.Empty).Replace(Sep, ' ').Trim();

    private byte[] Sign(byte[] payload) => HMACSHA256.HashData(_key, payload);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s = (s.Length % 4) switch { 2 => s + "==", 3 => s + "=", 0 => s, _ => string.Empty };
        if (s.Length == 0) return null;
        try
        {
            return Convert.FromBase64String(s);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
