using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Utils;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Outings;

public enum PhotonVerifyStatus
{
    Verified,
    NotFound,
    Unavailable,
}

// Name = Photon's own name of the matched feature (what is stored, never the typed text).
public sealed record PhotonVerifyResult(PhotonVerifyStatus Status, string? SourceId, string? Detail, string? Name = null)
{
    public static readonly PhotonVerifyResult NotFound = new(PhotonVerifyStatus.NotFound, null, null);
    public static readonly PhotonVerifyResult Unavailable = new(PhotonVerifyStatus.Unavailable, null, null);
}

// The ONE server call for a typed event venue: the app's Photon pick must exist in Photon with the same name within 50 m.
// Runs outside any transaction; timeout 2.5 s, a small breaker, and a 24 h Redis memo of verified picks. Typed HttpClient.
public sealed class PhotonPlaceVerifier(
    HttpClient http, IConfiguration configuration, ILogger<PhotonPlaceVerifier> logger, IConnectionMultiplexer? redis = null)
{
    public const string ConfigKey = "Photon:BaseUrl";
    public const string DefaultBaseUrl = "https://photon.developerbymistake.tech";
    public const double MatchMetres = 50;
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(2500);
    public static readonly TimeSpan MemoTtl = TimeSpan.FromHours(24);
    private const int BreakerFailures = 5;
    private static readonly TimeSpan BreakerOpenFor = TimeSpan.FromSeconds(30);

    // Process-wide: the typed client is transient.
    private static int _failures;
    private static long _openUntilTicks;

    public string BaseUrl => (configuration[ConfigKey] ?? DefaultBaseUrl).Trim().TrimEnd('/');

    public async Task<PhotonVerifyResult> VerifyAsync(string name, double latitude, double longitude, CancellationToken ct)
    {
        var memoKey = MemoKey(name, latitude, longitude);
        if (await MemoReadAsync(memoKey) is { } memo) return memo;
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _openUntilTicks)) return PhotonVerifyResult.Unavailable;

        PhotonResponse? body;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            var url = string.Create(CultureInfo.InvariantCulture,
                $"{BaseUrl}/api?q={Uri.EscapeDataString(name)}&lat={latitude:R}&lon={longitude:R}&limit=10");
            body = await http.GetFromJsonAsync<PhotonResponse>(url, cts.Token);
            Interlocked.Exchange(ref _failures, 0);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException && !ct.IsCancellationRequested)
        {
            if (Interlocked.Increment(ref _failures) >= BreakerFailures)
                Interlocked.Exchange(ref _openUntilTicks, (DateTime.UtcNow + BreakerOpenFor).Ticks);
            logger.LogWarning("outing.photon.unavailable {Error}", ex.GetType().FullName);
            return PhotonVerifyResult.Unavailable;
        }

        var result = Match(body, name, latitude, longitude);
        if (result.Status == PhotonVerifyStatus.Verified) await MemoWriteAsync(memoKey, result);
        return result;
    }

    // Same folded name, within MatchMetres of the pick.
    public static PhotonVerifyResult Match(PhotonResponse? body, string name, double latitude, double longitude)
    {
        var want = SearchKeys.Fold(name);
        if (want.Length == 0 || body?.Features is not { Count: > 0 } features) return PhotonVerifyResult.NotFound;
        foreach (var f in features)
        {
            if (f.Geometry?.Coordinates is not { Length: >= 2 } c || f.Properties?.Name is not { } fname) continue;
            if (SearchKeys.Fold(fname) != want) continue;
            if (Metres(latitude, longitude, c[1], c[0]) > MatchMetres) continue;
            var p = f.Properties;
            var detail = string.Join(", ", new[] { p.Street, p.District, p.City }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            var id = p.OsmType is { } t && p.OsmId is { } oid ? $"{t}{oid}" : null;
            return new PhotonVerifyResult(PhotonVerifyStatus.Verified, id, detail, fname);
        }
        return PhotonVerifyResult.NotFound;
    }

    public static double Metres(double lat1, double lon1, double lat2, double lon2)
    {
        const double r = 6371000;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLon = (lon2 - lon1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    public static string MemoKey(string name, double latitude, double longitude)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{SearchKeys.Fold(name)}|{latitude:F5}|{longitude:F5}");
        return "pr:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    private async Task<PhotonVerifyResult?> MemoReadAsync(string key)
    {
        if (redis is null) return null;
        try
        {
            var value = await redis.GetDatabase().StringGetAsync(key);
            if (value.IsNullOrEmpty) return null;
            // A memo without the source name (older shape) is a miss.
            var parts = value.ToString().Split('\u001f');
            return parts.Length == 3
                ? new PhotonVerifyResult(PhotonVerifyStatus.Verified, parts[0].Length == 0 ? null : parts[0], parts[1], parts[2])
                : null;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            return null;
        }
    }

    private async Task MemoWriteAsync(string key, PhotonVerifyResult result)
    {
        if (redis is null) return;
        try
        {
            await redis.GetDatabase().StringSetAsync(key, $"{result.SourceId}\u001f{result.Detail}\u001f{result.Name}", MemoTtl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            // A lost memo costs one more Photon call.
        }
    }

    public sealed class PhotonResponse
    {
        [JsonPropertyName("features")]
        public List<PhotonFeature>? Features { get; set; }
    }

    public sealed class PhotonFeature
    {
        [JsonPropertyName("geometry")]
        public PhotonGeometry? Geometry { get; set; }

        [JsonPropertyName("properties")]
        public PhotonProperties? Properties { get; set; }
    }

    public sealed class PhotonGeometry
    {
        [JsonPropertyName("coordinates")]
        public double[]? Coordinates { get; set; }
    }

    public sealed class PhotonProperties
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("street")]
        public string? Street { get; set; }

        [JsonPropertyName("district")]
        public string? District { get; set; }

        [JsonPropertyName("city")]
        public string? City { get; set; }

        [JsonPropertyName("osm_type")]
        public string? OsmType { get; set; }

        [JsonPropertyName("osm_id")]
        public long? OsmId { get; set; }
    }
}
