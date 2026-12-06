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

    // Ids per multi-key read and per `= ANY(@ids)` statement.
    public const int LookupBatch = 500;

    public async Task<IReadOnlySet<Guid>?> InactiveAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default)
    {
        var inactive = new HashSet<Guid>();
        if (sessionIds.Count == 0) return inactive;
        if (redis.Configured && !redis.Available) return null; // Redis down: no cache to trust and no stampede onto the database
        var misses = new List<Guid>();
        foreach (var batch in sessionIds.Chunk(LookupBatch)) // batch-loop: one multi-key read per LookupBatch ids
        {
            if (!redis.Configured)
            {
                misses.AddRange(batch);
                continue;
            }
            var (ran, values) = await redis.TryRunAsync(r => r.StringGetAsync(batch.Select(id => (RedisKey)Key(id)).ToArray()), Array.Empty<RedisValue>());
            if (!ran || values.Length != batch.Length) return null;
            for (var i = 0; i < batch.Length; i++)
                if (!(values[i].HasValue && Guid.TryParse((string?)values[i], out _))) misses.Add(batch[i]);
        }
        foreach (var batch in misses.Chunk(LookupBatch)) // batch-loop: one statement per LookupBatch cache misses
        {
            var ids = batch;
            var active = await db.Sessions.AsNoTracking().Where(s => ids.Contains(s.Id) && s.IsActive && s.ExpiresAt > DateTime.UtcNow)
                .Select(s => s.Id).ToListAsync(ct);
            inactive.UnionWith(batch.Except(active));
        }
        return inactive;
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
