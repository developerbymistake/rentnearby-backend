using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Data;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services;

// Scoped. Warm = one Redis GET and no SQL; cold = one SQL and one Redis write. The user index sessu:{userId} holds the
// session ids cached for that user, so ending a user's sessions needs no session row (a login deletes the rows).
public sealed class SessionCache(ApplicationDbContext db, RedisGuarded redis, EdgeMetrics? metrics = null) : ISessionCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    public const int UserIndexSeconds = 120;

    public static string Key(Guid sessionId) => $"sess:{sessionId:N}";

    public static string UserKey(Guid userId) => $"sessu:{userId:N}";

    // KEYS sess, sessu. ARGV role id, ttl seconds, session id, index seconds.
    internal const string StoreScript = """
        redis.call('SET', KEYS[1], ARGV[1], 'EX', tonumber(ARGV[2]))
        redis.call('SADD', KEYS[2], ARGV[3])
        redis.call('EXPIRE', KEYS[2], tonumber(ARGV[4]))
        return 1
        """;

    // KEYS sessu. ARGV key prefix.
    internal const string RemoveUserScript = """
        local ids = redis.call('SMEMBERS', KEYS[1])
        for i = 1, #ids do redis.call('DEL', ARGV[1] .. ids[i]) end
        redis.call('DEL', KEYS[1])
        return #ids
        """;

    public async Task<Guid?> GetAsync(Guid sessionId, CancellationToken ct = default)
    {
        var cached = await redis.TryAsync(r => r.StringGetAsync(Key(sessionId)), RedisValue.Null);
        if (cached.HasValue && Guid.TryParse((string?)cached, out var role))
        {
            metrics?.SessionCache(true);
            return role;
        }
        metrics?.SessionCache(false);

        var row = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.IsActive && s.ExpiresAt > DateTime.UtcNow)
            .Select(s => new { s.UserId, s.User.RoleId })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;

        await redis.TryAsync(async r =>
        {
            await r.ScriptEvaluateAsync(StoreScript,
                [Key(sessionId), UserKey(row.UserId)],
                [row.RoleId.ToString("N"), (int)Ttl.TotalSeconds, sessionId.ToString("N"), UserIndexSeconds]);
            return true;
        }, false);
        return row.RoleId;
    }

    public Task RemoveAsync(Guid sessionId, CancellationToken ct = default)
        => redis.TryAsync(r => r.KeyDeleteAsync(Key(sessionId)), false);

    public Task RemoveUserAsync(Guid userId, CancellationToken ct = default) => RemoveUserAsync(redis, userId);

    public static Task RemoveUserAsync(RedisGuarded guard, Guid userId)
        => guard.TryAsync(async r =>
        {
            await r.ScriptEvaluateAsync(RemoveUserScript, [UserKey(userId)], ["sess:"]);
            return true;
        }, false);
}
