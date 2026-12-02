using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using RentNearBy.Core.DTOs.Responses;

namespace RentNearBy.Core.Models;

public static class TripSpotStatuses
{
    public const string Ready = "Ready";
    public const string NotReady = "NotReady";
    public const string Stale = "Stale";
}

public static class TripErrorTypes
{
    public const string TripNotFound = "TripNotFound";
    public const string SpotsUnavailable = "SpotsUnavailable";
    public const string TripPlannerDisabled = "TripPlannerDisabled";
    public const string CityNotFound = "CityNotFound";
    public const string TooManySpots = "TooManySpots";
    public const string TooManySpotsPerDay = "TooManySpotsPerDay";
    public const string TooManySpotsForDays = "TooManySpotsForDays";
    public const string CitiesUnavailable = "TripCitiesUnavailable";
    public const string TripNotPlanned = "TripNotPlanned";
    public const string TripHasLiveEnquiries = "TripHasLiveEnquiries";
    public const string TripChanged = "TripChanged";
    public const string SpotNotFound = "SpotNotFound";
    public const string UndoWindowOver = "UndoWindowOver";
    // 409: the trip was compacted (plan removed, summary kept); only reads, mute, complete and delete still work.
    public const string TripArchived = "TripArchived";
}

public static class TripSpotLimits
{
    public const int SpotPhotoMax = 3;
    public const int SpotGalleryMax = 10;
    public const int SpotIdMaxLength = 64;
}

// Hard caps; TripPlannerOptions can only lower them.
public static class TripLimits
{
    public const int MaxSpots = 60;
    // Owner 2026-11-28 (I-41): a day-wise itinerary has at most 5 days.
    public const int MaxDays = 5;
    public const int MaxLegs = 4;
    public const int MaxSpotsPerDay = 6;
}

public static class TripCacheKeys
{
    public static string Spots(long key) => $"trip:spots3:{key}";
    public static string Stale(long key) => $"trip:spots3:{key}:stale";
    public static string Lock(long key) => $"trip:spots3:{key}:lock";
    // Read-only fallback and invalidate target for one release; remove afterwards.
    public static string Legacy(long key) => $"trip:spots2:{key}";
    public static string LegacyStale(long key) => $"trip:spots2:{key}:stale";
    public static string Supply(long key) => $"trip:supply:{key}";
    public const string CityCatalog = "trip:cities:catalog";
    public const string CityCatalogStale = "trip:cities:catalog:stale";
    public const string CityCatalogLock = "trip:cities:catalog:lock";

    // sha256 of the ordered "lon,lat" list (5 decimals), so the same stops share one geometry.
    public static string Route(IReadOnlyList<(double Lat, double Lon)> points)
    {
        var text = string.Join(';', points.Select(p =>
            $"{p.Lon.ToString("F5", CultureInfo.InvariantCulture)},{p.Lat.ToString("F5", CultureInfo.InvariantCulture)}"));
        return "trip:route:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

public static class RoadUnits
{
    public static int Minutes(double seconds) => (int)Math.Ceiling(seconds / 60.0);
    public static double Km(double metres) => Math.Round(metres / 1000.0, 1);
}

// Identical to Atlas, so the embedded-file fallback yields the same keys.
public static class CityKeys
{
    public const long First = 110000001L;
    public const int Step = 1;

    public static long FromIndex(int i) => First + Step * (long)i;
}

public static class TripJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Converters = { new EmptyStringNullableGuidConverter() },
    };
}

// Reads "" or whitespace as null (an empty id string is no id); any other text must be a Guid.
public sealed class EmptyStringNullableGuidConverter : JsonConverter<Guid?>
{
    public override bool HandleNull => true;

    public override Guid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("Invalid id");
        var text = reader.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (Guid.TryParseExact(text.Trim(), "D", out var id)) return id;
        throw new JsonException("Invalid id");
    }

    public override void Write(Utf8JsonWriter writer, Guid? value, JsonSerializerOptions options)
    {
        if (value is { } id) writer.WriteStringValue(id);
        else writer.WriteNullValue();
    }
}

public sealed class AtlasUnavailableException(string message) : Exception(message);

public static class TripGuideChoices
{
    public const string Find = "find";
    public const string Own = "own";
    public const string Skip = "skip";

    public static readonly string[] All = [Find, Own, Skip];
}

public static class TripStepKeys
{
    public const int MaxChoices = 30;
    public static readonly Regex Pattern = new(@"^(gettingThere|comingBack|taxi|stay:[1-9][0-9]?|between:[2-9][0-9]?)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValid(string? key) => key != null && Pattern.IsMatch(key);
}

public static class TripRowMarkStatuses
{
    public const string Own = "own";
    public const string Skipped = "skipped";

    public static readonly string[] All = [Own, Skipped];
}

public static class TripStepStatuses
{
    public const string NotStarted = "notStarted";
    public const string Chosen = "chosen";
    public const string Booked = "booked";
    public const string Own = "own";
    public const string Skipped = "skipped";

    public static readonly string[] All = [NotStarted, Chosen, Booked, Own, Skipped];
}

public static class TripStepRoles
{
    public const string GettingThere = "gettingThere";
    public const string ComingBack = "comingBack";
    // Travel between two cities (legs[k].arrival.journeyId); never a step.
    public const string Segment = "segment";

    public static readonly string[] All = [GettingThere, ComingBack];
}

// Redis value of TripCacheKeys.Spots / Stale.
public sealed class CachedCitySpots
{
    public long CityKey { get; set; }
    public string CityName { get; set; } = string.Empty;
    public string Status { get; set; } = TripSpotStatuses.NotReady;
    public DateTime? GeneratedAt { get; set; }
    public DateTime FetchedAt { get; set; }
    public List<TripSpotDto> Spots { get; set; } = new();
    // Spot id -> gallery URLs, only spots that have one; spot items always carry Gallery = null.
    public Dictionary<string, List<string>> Galleries { get; set; } = new();
}

public sealed record AtlasCityChangedMessage(long CityKey, DateTime ChangedAt);

// Atlas CitySpotsDto.
public sealed class AtlasCitySpots
{
    public long CityKey { get; set; }
    public string CityName { get; set; } = string.Empty;
    public string? DistrictName { get; set; }
    public string? StateName { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public bool TripEnabled { get; set; }
    public bool IsPopularDestination { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime? GeneratedAt { get; set; }
    public int SpotCount { get; set; }
    public List<TripSpotDto> Spots { get; set; } = new();
}

// Atlas CityDto.
public sealed class AtlasCity
{
    public long CityKey { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid DistrictId { get; set; }
    public string DistrictName { get; set; } = string.Empty;
    public string StateName { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? ImageUrl { get; set; }
    public bool IsTripEnabled { get; set; }
    public bool IsPopularDestination { get; set; }
    public string Status { get; set; } = string.Empty;
    public int SpotCount { get; set; }
    public DateTime UpdatedAt { get; set; }
}

// Atlas TripCityPageDto.
public sealed class AtlasCityPage
{
    public List<AtlasCity> Items { get; set; } = new();
    public bool HasMore { get; set; }
    public DateTime CatalogUpdatedAt { get; set; }
    public int CatalogCount { get; set; }
}

// Atlas /cities/version.
public sealed class AtlasCatalogVersion
{
    public DateTime UpdatedAt { get; set; }
    public int Count { get; set; }
}

// Redis value of TripCacheKeys.CityCatalog / CityCatalogStale, and the in-process copy.
public sealed class TripCityCatalogSnapshot
{
    // Stored copies with another format (0 = no key, 1 = before the popular flag, 2 = before the cover url) are ignored.
    // The default stays 0 so an old Redis value deserializes as 0; Build stamps CurrentFormat.
    public const int CurrentFormat = 3;
    public int Format { get; set; }
    public string Version { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }
    public int Count { get; set; }
    public DateTime FetchedAt { get; set; }
    // True only on the served-from-stale path, never stored true.
    public bool IsStale { get; set; }
    // Ordered by Name (OrdinalIgnoreCase), then CityKey.
    public List<TripCityInfo> Cities { get; set; } = new();

    // "<unix ms of UpdatedAt>-<count>"; the app compares it as an opaque string.
    public static string VersionOf(DateTime updatedAtUtc, int count)
        => $"{new DateTimeOffset(DateTime.SpecifyKind(updatedAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds()}-{count}";
}

public sealed class TripCityInfo
{
    public long CityKey { get; set; }
    public string Name { get; set; } = string.Empty;
    public string DistrictName { get; set; } = string.Empty;
    public string StateName { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? ImageUrl { get; set; }
    // Cloudinary thumbnail of ImageUrl, else of the best spot image; null when the city has none. Filled by the catalog.
    public string? CoverUrl { get; set; }
    public bool IsPopularDestination { get; set; }
    public string Status { get; set; } = TripSpotStatuses.NotReady;
    public int SpotCount { get; set; }
}

// n x n, indexed like the spot list; null cells become estimates.
public sealed record RoadMatrix(int[,]? Minutes, double[,]? Km, bool[,] IsEstimate);

// Raw OSRM table: sources x destinations, seconds and metres; null = no route.
public sealed record RoadTable(double?[,] Seconds, double?[,] Metres);

public sealed record RoadRoute(int Minutes, double Km, JsonElement Geometry);
