using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RentNearBy.Core.Models.Face;

public static class FaceRules
{
    public static readonly IReadOnlyList<string> StepCatalog = ["blink", "turn_left", "turn_right"];
    public const int StepsPerSession = 2;
    public const string FrontLens = "front";
    public const int MaxLandmarkJsonBytes = 16 * 1024;

    public static string[] ChooseSteps(Func<int, int> pick)
    {
        var pool = StepCatalog.ToList();
        var steps = new string[StepsPerSession];
        for (var i = 0; i < steps.Length; i++)
        {
            var at = pick(pool.Count);
            steps[i] = pool[at];
            pool.RemoveAt(at);
        }
        return steps;
    }

    public static string NewNonce()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string IntegrityNonce(string nonce, Guid userId, Guid sessionId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{nonce}|{userId:N}|{sessionId:N}"));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string FrameBundleHash(IReadOnlyList<byte[]> frames)
    {
        using var sha = SHA256.Create();
        foreach (var frame in frames) sha.TransformBlock(frame, 0, frame.Length, null, 0);
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    public static string IntegrityRequestHash(string seed, string frameHash)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{seed}|{frameHash}"));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool NonceEquals(string? a, string? b)
        => a is not null && b is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public static string? DeviceHash(string? deviceId, string salt)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 200) return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId.Trim() + "|" + salt))).ToLowerInvariant();
    }

    public static bool TryParseKey(string? key, out Guid sessionId, out int attempt)
    {
        sessionId = Guid.Empty;
        attempt = 0;
        if (string.IsNullOrEmpty(key) || key.Length > 80) return false;
        var colon = key.IndexOf(':');
        return colon > 0 && Guid.TryParse(key.AsSpan(0, colon), out sessionId)
            && int.TryParse(key.AsSpan(colon + 1), out attempt) && attempt is >= 1 and <= 9;
    }

    public static string KeyOf(Guid sessionId, int attempt) => $"{sessionId:D}:{attempt}";

    public static bool IsJpeg(ReadOnlySpan<byte> head) => head.Length >= 4 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF;

    public static bool TryJpegSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (!IsJpeg(data)) return false;
        var i = 2;
        while (i + 4 <= data.Length)
        {
            if (data[i] != 0xFF) return false;
            var marker = data[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD8)) { i += 2; continue; }
            if (marker == 0xD9 || marker == 0xDA) return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 2, 2));
            if (length < 2) return false;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (i + 9 > data.Length) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 5, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 7, 2));
                return width > 0 && height > 0;
            }
            i += 2 + length;
        }
        return false;
    }

    // What a frame must satisfy before anything is stored. `reason` is internal (abuse log); the user only ever sees FaceFramesInvalid.
    public static bool FrameOk(ReadOnlySpan<byte> data, FaceOptions o, out string reason)
    {
        if (!IsJpeg(data)) { reason = "magic"; return false; }
        if (!TryJpegSize(data, out var w, out var h)) { reason = "header"; return false; }
        if (Math.Min(w, h) < o.FrameMinEdgePx) { reason = "small"; return false; }
        if (Math.Max(w, h) > o.FrameMaxEdgePx) { reason = "large"; return false; }
        reason = string.Empty;
        return true;
    }

    public static bool FramesShapeOk(IReadOnlyList<long> sizes, FaceOptions o)
    {
        if (sizes.Count < o.FrameMin || sizes.Count > o.FrameMax) return false;
        long total = 0;
        foreach (var size in sizes)
        {
            if (size <= 0) return false;
            total += size;
        }
        return total <= o.FrameMaxBytes;
    }

    // Location sanity (range, accuracy, not the (0,0) default). The mock flag is carried, never a reason to refuse.
    public static bool LocationOk(double? lat, double? lon, double? accuracyMeters, FaceOptions o)
    {
        if (lat is not { } la || lon is not { } lo || accuracyMeters is not { } acc) return false;
        if (double.IsNaN(la) || double.IsNaN(lo) || double.IsNaN(acc)) return false;
        if (la is < -90 or > 90 || lo is < -180 or > 180) return false;
        if (la == 0 && lo == 0) return false;
        return acc > 0 && acc <= o.MaxAccuracyMeters;
    }

    public static float Round(double degrees) => (float)Math.Round(degrees, 2, MidpointRounding.AwayFromZero);
}
