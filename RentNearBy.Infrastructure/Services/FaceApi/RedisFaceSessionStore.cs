using System.Text.Json;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.FaceApi;

public sealed class RedisFaceSessionStore(RedisGuarded redis) : IFaceSessionStore
{
    // KEYS: active lock, session record, nonce, earlier nonce, earlier claim. ARGV: session id, session json, active+nonce ttl, session ttl, earlier id.
    // One atomic step, so a half-made session (lock without nonce) cannot exist. An earlier attempt is replaced unless its upload holds the claim.
    public const string StartScript = """
        local held = redis.call('GET', KEYS[1])
        if held then
            if held ~= ARGV[5] or redis.call('EXISTS', KEYS[5]) == 1 then return 0 end
            redis.call('DEL', KEYS[4])
        end
        redis.call('SET', KEYS[1], ARGV[1], 'EX', tonumber(ARGV[3]))
        redis.call('SET', KEYS[2], ARGV[2], 'EX', tonumber(ARGV[4]))
        redis.call('SET', KEYS[3], '1', 'EX', tonumber(ARGV[3]))
        return 1
        """;

    public const string ReleaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
        return 0
        """;

    public bool IsAvailable => redis.Available;

    public async Task<bool> TryStartAsync(FaceSessionRecord s, TimeSpan sessionTtl, TimeSpan nonceTtl)
    {
        var held = await Run(db => db.StringGetAsync(FaceKeys.Active(s.UserId)));
        var earlier = Guid.TryParseExact((string?)held, "N", out var id) ? id : Guid.Empty;
        var result = await Run(db => db.ScriptEvaluateAsync(StartScript,
            [FaceKeys.Active(s.UserId), FaceKeys.Session(s.SessionId), FaceKeys.Nonce(s.SessionId), FaceKeys.Nonce(earlier), FaceKeys.Claim(earlier)],
            [s.SessionId.ToString("N"), JsonSerializer.Serialize(s), (long)Math.Ceiling(nonceTtl.TotalSeconds), (long)Math.Ceiling(sessionTtl.TotalSeconds), earlier.ToString("N")]));
        return (long)result == 1;
    }

    public async Task<FaceSessionRecord?> GetSessionAsync(Guid sessionId)
    {
        var value = await Run(db => db.StringGetAsync(FaceKeys.Session(sessionId)));
        if (value.IsNullOrEmpty) return null;
        try
        {
            return JsonSerializer.Deserialize<FaceSessionRecord>((string)value!);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool> NonceAliveAsync(Guid sessionId) => await Run(db => db.KeyExistsAsync(FaceKeys.Nonce(sessionId)));

    public async Task<bool> ConsumeNonceAsync(Guid sessionId) => await Run(db => db.KeyDeleteAsync(FaceKeys.Nonce(sessionId)));

    public async Task<bool> TryClaimAsync(Guid sessionId, TimeSpan ttl)
        => await Run(db => db.StringSetAsync(FaceKeys.Claim(sessionId), "1", ttl, When.NotExists));

    public async Task<bool> ClaimHeldAsync(Guid sessionId) => await Run(db => db.KeyExistsAsync(FaceKeys.Claim(sessionId)));

    public async Task<bool> TrySetReplayAsync(string frameHash, TimeSpan ttl)
        => await Run(db => db.StringSetAsync(FaceKeys.Replay(frameHash), "1", ttl, When.NotExists));

    public async Task ReleaseClaimAsync(Guid sessionId) => await Run(db => db.KeyDeleteAsync(FaceKeys.Claim(sessionId)));

    public async Task ReleaseActiveAsync(Guid userId, Guid sessionId)
        => await Run(db => db.ScriptEvaluateAsync(ReleaseScript, [FaceKeys.Active(userId)], [sessionId.ToString("N")]));

    public async Task SetPayloadAsync(Guid checkId, string json, TimeSpan ttl)
        => await Run(db => db.StringSetAsync(FaceKeys.Payload(checkId), json, ttl));

    public async Task<string?> GetPayloadAsync(Guid checkId)
    {
        var value = await Run(db => db.StringGetAsync(FaceKeys.Payload(checkId)));
        return value.IsNullOrEmpty ? null : (string?)value;
    }

    public async Task DeletePayloadAsync(Guid checkId) => await Run(db => db.KeyDeleteAsync(FaceKeys.Payload(checkId)));

    public async Task SetResultAsync(Guid checkId, FaceResult result, TimeSpan ttl)
        => await Run(db => db.StringSetAsync(FaceKeys.Result(checkId), result.Encode(), ttl));

    public async Task<FaceResult?> GetResultAsync(Guid checkId)
    {
        var (ran, value) = await redis.TryRunAsync(db => db.StringGetAsync(FaceKeys.Result(checkId)), RedisValue.Null);
        return ran && !value.IsNullOrEmpty ? FaceResult.Decode(value) : null;
    }

    private async Task<T> Run<T>(Func<IDatabase, Task<T>> call)
    {
        var (ran, value) = await redis.TryRunAsync(call, default!);
        return ran ? value : throw new FaceStoreUnavailableException();
    }
}
