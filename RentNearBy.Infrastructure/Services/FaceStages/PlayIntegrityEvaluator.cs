using System.Text.Json;
using RentNearBy.Core.Interfaces.Face;

namespace RentNearBy.Infrastructure.Services.FaceStages;

// The verdict rules over a decoded Play Integrity payload (spec 12.9): the request must carry OUR nonce, the app must be ours and recognised
// by Play, and the device must reach the configured level. Pure; the Google call is in PlayIntegrityClient.
public static class PlayIntegrityEvaluator
{
    public const string Recognised = "PLAY_RECOGNIZED";
    public const string Device = "MEETS_DEVICE_INTEGRITY";
    public const string Strong = "MEETS_STRONG_INTEGRITY";

    public static IntegrityVerdict Evaluate(JsonElement payload, string expectedNonce, string packageName, IReadOnlySet<string> certDigests, string requiredLevel, DateTime nowUtc, TimeSpan maxAge)
    {
        if (!payload.TryGetProperty("requestDetails", out var request) || request.ValueKind != JsonValueKind.Object) return Untrusted("no request details");
        var nonce = Text(request, "nonce") ?? Text(request, "requestHash");
        // Google may hand the nonce back padded or in the other base64 alphabet; the bytes are what must match.
        if (nonce is null || !SameText(Normalise64(nonce), Normalise64(expectedNonce)))
            return Untrusted($"nonce got={nonce?.Length ?? 0} want={expectedNonce.Length}");
        if (!SameText(Text(request, "requestPackageName") ?? string.Empty, packageName)) return Untrusted("package");
        if (long.TryParse(Text(request, "timestampMillis"), out var millis))
        {
            var issued = DateTimeOffset.FromUnixTimeMilliseconds(millis).UtcDateTime;
            if (issued > nowUtc.AddMinutes(5) || nowUtc - issued > maxAge) return Untrusted("token age");
        }
        else return Untrusted("no time");

        if (!payload.TryGetProperty("appIntegrity", out var app) || app.ValueKind != JsonValueKind.Object) return Untrusted("no app verdict");
        if (Text(app, "appRecognitionVerdict") != Recognised) return Untrusted("app");
        if (!SameText(Text(app, "packageName") ?? string.Empty, packageName)) return Untrusted("app package");
        if (certDigests.Count == 0 || !Strings(app, "certificateSha256Digest").Any(d => certDigests.Contains(Normalise(d)))) return Untrusted("certificate");

        var labels = payload.TryGetProperty("deviceIntegrity", out var device) ? Strings(device, "deviceRecognitionVerdict").ToList() : [];
        var ok = requiredLevel == Strong ? labels.Contains(Strong) : labels.Contains(Device) || labels.Contains(Strong);
        if (!ok) return Untrusted("device");
        return new IntegrityVerdict(IntegrityOutcome.Trusted, labels.Contains(Strong) ? "strong" : "device");
    }

    private static string Normalise64(string value) => value.TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Normalise(string digest)
    {
        var d = digest.Trim();
        if (d.Contains(':') || (d.Length == 64 && d.All(Uri.IsHexDigit)))
        {
            try
            {
                return Convert.ToBase64String(Convert.FromHexString(d.Replace(":", string.Empty))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            }
            catch (FormatException)
            {
                return d;
            }
        }
        return d.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static IntegrityVerdict Untrusted(string why) => new(IntegrityOutcome.Untrusted, why);

    private static bool SameText(string a, string b) => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));

    private static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null : null;

    private static IEnumerable<string> Strings(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!) : [];
}
