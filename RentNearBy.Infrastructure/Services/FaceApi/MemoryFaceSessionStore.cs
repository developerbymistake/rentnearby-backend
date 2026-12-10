using System.Collections.Concurrent;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceApi;

// Single-process stand-in used when REDIS_URL is not set (development, tests). Same contract as the Redis store; never used where Redis is configured.
public sealed class MemoryFaceSessionStore(TimeProvider? clock = null) : IFaceSessionStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (string Value, DateTimeOffset Until)> _keys = new();
    private readonly object _gate = new();

    public bool IsAvailable => true;

    public Task<bool> TryStartAsync(FaceSessionRecord s, TimeSpan sessionTtl, TimeSpan nonceTtl)
    {
        lock (_gate)
        {
            if (Live(FaceKeys.Active(s.UserId)) is { } held)
            {
                var earlier = Guid.ParseExact(held, "N");
                if (Live(FaceKeys.Claim(earlier)) is not null) return Task.FromResult(false);
                _keys.TryRemove(FaceKeys.Nonce(earlier), out _);
            }
            Put(FaceKeys.Active(s.UserId), s.SessionId.ToString("N"), nonceTtl);
            Put(FaceKeys.Session(s.SessionId), System.Text.Json.JsonSerializer.Serialize(s), sessionTtl);
            Put(FaceKeys.Nonce(s.SessionId), "1", nonceTtl);
            return Task.FromResult(true);
        }
    }

    public Task<FaceSessionRecord?> GetSessionAsync(Guid sessionId)
    {
        var value = Live(FaceKeys.Session(sessionId));
        return Task.FromResult(value is null ? null : System.Text.Json.JsonSerializer.Deserialize<FaceSessionRecord>(value));
    }

    public Task<bool> NonceAliveAsync(Guid sessionId) => Task.FromResult(Live(FaceKeys.Nonce(sessionId)) is not null);

    public Task<bool> ConsumeNonceAsync(Guid sessionId)
    {
        lock (_gate)
            return Task.FromResult(Live(FaceKeys.Nonce(sessionId)) is not null && _keys.TryRemove(FaceKeys.Nonce(sessionId), out _));
    }

    public Task<bool> TryClaimAsync(Guid sessionId, TimeSpan ttl)
    {
        lock (_gate)
        {
            if (Live(FaceKeys.Claim(sessionId)) is not null) return Task.FromResult(false);
            Put(FaceKeys.Claim(sessionId), "1", ttl);
            return Task.FromResult(true);
        }
    }

    public Task<bool> ClaimHeldAsync(Guid sessionId)
    {
        lock (_gate) return Task.FromResult(Live(FaceKeys.Claim(sessionId)) is not null);
    }

    public Task<bool> TrySetReplayAsync(string frameHash, TimeSpan ttl)
    {
        lock (_gate)
        {
            if (Live(FaceKeys.Replay(frameHash)) is not null) return Task.FromResult(false);
            Put(FaceKeys.Replay(frameHash), "1", ttl);
            return Task.FromResult(true);
        }
    }

    public Task ReleaseClaimAsync(Guid sessionId) { _keys.TryRemove(FaceKeys.Claim(sessionId), out _); return Task.CompletedTask; }

    public Task ReleaseActiveAsync(Guid userId, Guid sessionId)
    {
        lock (_gate)
            if (Live(FaceKeys.Active(userId)) == sessionId.ToString("N")) _keys.TryRemove(FaceKeys.Active(userId), out _);
        return Task.CompletedTask;
    }

    public Task SetPayloadAsync(Guid checkId, string json, TimeSpan ttl) { Put(FaceKeys.Payload(checkId), json, ttl); return Task.CompletedTask; }

    public Task<string?> GetPayloadAsync(Guid checkId) => Task.FromResult(Live(FaceKeys.Payload(checkId)));

    public Task DeletePayloadAsync(Guid checkId) { _keys.TryRemove(FaceKeys.Payload(checkId), out _); return Task.CompletedTask; }

    public Task SetResultAsync(Guid checkId, FaceResult result, TimeSpan ttl) { Put(FaceKeys.Result(checkId), result.Encode(), ttl); return Task.CompletedTask; }

    public Task<FaceResult?> GetResultAsync(Guid checkId) => Task.FromResult(FaceResult.Decode(Live(FaceKeys.Result(checkId))));

    private void Put(string key, string value, TimeSpan ttl) => _keys[key] = (value, _clock.GetUtcNow() + ttl);

    private string? Live(string key)
    {
        if (!_keys.TryGetValue(key, out var entry)) return null;
        if (entry.Until > _clock.GetUtcNow()) return entry.Value;
        _keys.TryRemove(key, out _);
        return null;
    }
}
