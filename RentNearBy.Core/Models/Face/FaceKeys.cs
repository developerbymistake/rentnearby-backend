using System.Text.Json;
using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Face;

public static class FaceKeys
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    // Plain keys (not rate-limit keys).
    public static string Session(Guid sessionId) => $"face:sess:{sessionId:N}";
    public static string Nonce(Guid sessionId) => $"face:nonce:{sessionId:N}";
    public static string Claim(Guid sessionId) => $"face:claim:{sessionId:N}";
    public static string Replay(string frameHash) => $"face:replay:{frameHash}";
    public static string Active(Guid userId) => $"face:active:{userId:N}";
    // The part of the frames request the worker needs but the table must not hold (integrity token, timings, landmarks).
    public static string Payload(Guid checkId) => $"face:payload:{checkId:N}";
    public static string Result(Guid checkId) => $"face:res:{checkId:N}";

    public static BuddyRateLimit Sessions(Guid userId, int max) => new($"face:sess:u:{userId:N}", max, Hour);
    public static BuddyRateLimit Device(string deviceHash, int max) => new($"face:dev:{deviceHash}", max, Day);
    public static BuddyRateLimit Ip(string ip, int max) => new($"face:ip:{ip}", max, Hour);
    public static BuddyRateLimit Bad(Guid userId, int max) => new($"face:bad:{userId:N}", max, Hour);
}

public sealed record FaceResult(Guid UserId, string State, int TriesLeft, DateTime? NextTryAt, string? Hint = null)
{
    public string Encode() => JsonSerializer.Serialize(new Wire(UserId, State, TriesLeft, NextTryAt, Hint));

    public static FaceResult? Decode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            var w = JsonSerializer.Deserialize<Wire>(value);
            return w is null || w.U == Guid.Empty || !FaceUserStates.All.Contains(w.S) ? null : new FaceResult(w.U, w.S, w.T, w.N, w.H is null || FaceHints.All.Contains(w.H) ? w.H : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Wire(Guid U, string S, int T, DateTime? N, string? H = null);
}

public sealed record FaceSessionRecord(Guid SessionId, Guid UserId, string Nonce, string[] Steps, string? DeviceHash, DateTime CreatedAt);
