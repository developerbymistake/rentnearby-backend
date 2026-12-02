using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using StackExchange.Redis;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// One Redis set per Free sender per IST day (DirectTextDay.Key): its members are the client message ids that hold a slot, so
// a retry or a parallel twin of the same message never takes a second one. The key ends at the next 00:00 IST.
public sealed class DirectTextQuota(ApplicationDbContext db, RedisGuarded redis, TimeProvider clock) : IDirectTextQuota
{
    internal const string TakeScript = """
        if redis.call('SISMEMBER', KEYS[1], ARGV[1]) == 1 then return 2 end
        if redis.call('SCARD', KEYS[1]) >= tonumber(ARGV[2]) then return 0 end
        redis.call('SADD', KEYS[1], ARGV[1])
        redis.call('EXPIREAT', KEYS[1], ARGV[3])
        return 1
        """;

    // SADD of the same id is a no-op and the set never grows past the stored texts of the day.
    internal const string RestoreScript = """
        for i = 2, #ARGV do redis.call('SADD', KEYS[1], ARGV[i]) end
        redis.call('EXPIREAT', KEYS[1], ARGV[1])
        return redis.call('SCARD', KEYS[1])
        """;

    private const string TodayTexts = $"""
        FROM "ChatRoomMembers" mm
        JOIN "ChatRooms" r ON r."Id" = mm."RoomId" AND r."Kind" = '{ChatKinds.Direct}'
        JOIN "ChatMessages" m ON m."RoomId" = mm."RoomId" AND m."SenderId" = mm."UserId" AND m."ClientMessageId" IS NOT NULL
        WHERE mm."UserId" = @me AND mm."SentCount" > 0 AND m."CreatedAt" >= @since
        """;

    internal static readonly string SpentTodaySql = $"""
        SELECT count(*)::int AS "Value"
        {TodayTexts} AND m."ClientMessageId" <> @client
        """;

    internal static readonly string StoredTodaySql = $"""
        SELECT x."ClientMessageId" AS "Value" FROM (
          SELECT m."ClientMessageId", m."CreatedAt"
          {TodayTexts}
          ORDER BY m."CreatedAt" LIMIT {SocialLimits.FreeDirectTextsPerDay}) x
        """;

    private DateOnly Today => DirectTextDay.Of(clock.GetUtcNow().UtcDateTime);

    public DateTime ResetsAtUtc() => DirectTextDay.ResetsAtUtc(Today);

    public async Task<DirectTextSlot> TakeAsync(Guid userId, Guid clientMessageId, CancellationToken ct = default)
    {
        var day = Today;
        var endsAt = new DateTimeOffset(DirectTextDay.ResetsAtUtc(day)).ToUnixTimeSeconds();
        var (ran, code) = await redis.TryRunAsync(async r => (long)await r.ScriptEvaluateAsync(TakeScript,
            [new RedisKey(DirectTextDay.Key(userId, day))],
            [clientMessageId.ToString("N"), SocialLimits.FreeDirectTextsPerDay, endsAt]), -1L);
        var state = !ran ? DirectTextTake.Unknown : code switch
        {
            1 => DirectTextTake.Taken,
            2 => DirectTextTake.Held,
            _ => DirectTextTake.Spent,
        };
        return new DirectTextSlot(state, day);
    }

    public Task ReleaseAsync(Guid userId, Guid clientMessageId, DateOnly day)
        => redis.TryAsync(r => r.SetRemoveAsync(DirectTextDay.Key(userId, day), clientMessageId.ToString("N")), false);

    public async Task<bool> SpentAsync(Guid userId, CancellationToken ct = default)
    {
        var (ran, used) = await redis.TryRunAsync(r => r.SetLengthAsync(DirectTextDay.Key(userId, Today)), 0L);
        return ran ? used >= SocialLimits.FreeDirectTextsPerDay : await SpentInDbAsync(userId, null, ct);
    }

    public async Task<bool> SpentInDbAsync(Guid userId, Guid? exceptClientMessageId, CancellationToken ct = default)
    {
        var used = (await db.Database.SqlQueryRaw<int>(SpentTodaySql, Uuid("me", userId),
            At("since", DirectTextDay.StartUtc(Today)), Uuid("client", exceptClientMessageId ?? Guid.Empty)).ToListAsync(ct)).FirstOrDefault();
        return used >= SocialLimits.FreeDirectTextsPerDay;
    }

    public async Task RestoreAsync(Guid userId, CancellationToken ct = default)
    {
        if (!redis.Available) return;
        var day = Today;
        var ids = await db.Database.SqlQueryRaw<Guid>(StoredTodaySql, Uuid("me", userId), At("since", DirectTextDay.StartUtc(day))).ToListAsync(ct);
        await WriteBackAsync(userId, day, ids);
    }

    internal Task WriteBackAsync(Guid userId, DateOnly day, IReadOnlyList<Guid> clientMessageIds)
    {
        if (clientMessageIds.Count == 0) return Task.CompletedTask;
        var argv = new RedisValue[clientMessageIds.Count + 1];
        argv[0] = new DateTimeOffset(DirectTextDay.ResetsAtUtc(day)).ToUnixTimeSeconds();
        for (var i = 0; i < clientMessageIds.Count; i++) argv[i + 1] = clientMessageIds[i].ToString("N");
        return redis.TryAsync(async r => (long)await r.ScriptEvaluateAsync(RestoreScript, [new RedisKey(DirectTextDay.Key(userId, day))], argv), 0L);
    }
}
