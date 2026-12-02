using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Social;

public static class ProfileViewKeys
{
    public const string Queue = "pv:q";
    // The queue keeps only the newest items when the drain job is behind.
    public const int QueueMax = 200_000;
    public static readonly TimeSpan DedupeFor = TimeSpan.FromHours(26);

    // One mark per (viewed, viewer, IST day).
    public static string Mark(Guid viewedId, Guid viewerId, DateOnly istDay) => $"pv:{viewedId:N}:{viewerId:N}:{istDay.DayNumber}";

    // Queue item: viewed|viewer|dayNumber|unixMs.
    public static string Item(Guid viewedId, Guid viewerId, DateOnly istDay, DateTime nowUtc)
        => $"{viewedId:N}|{viewerId:N}|{istDay.DayNumber}|{new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds()}";

    public static bool TryParse(string? item, out Guid viewedId, out Guid viewerId, out DateOnly istDay, out DateTime atUtc)
    {
        viewedId = viewerId = Guid.Empty;
        istDay = default;
        atUtc = default;
        var parts = item?.Split('|');
        if (parts is not { Length: 4 }) return false;
        if (!Guid.TryParseExact(parts[0], "N", out viewedId) || !Guid.TryParseExact(parts[1], "N", out viewerId)) return false;
        if (!int.TryParse(parts[2], out var day) || !long.TryParse(parts[3], out var ms)) return false;
        if (day < 0 || ms < 0) return false;
        istDay = DateOnly.FromDayNumber(day);
        atUtc = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        return viewedId != viewerId;
    }
}

// The request path writes Redis only: SET NX of the day mark and RPUSH of the item in ONE script call, fire and forget.
// Redis down, breaker open or no Redis = the view is not recorded. Never throws.
public sealed class ProfileViewRecorder(RedisGuarded redis, TimeProvider clock, ILogger<ProfileViewRecorder> logger) : IProfileViewRecorder
{
    internal const string Script = """
        if redis.call('SET', KEYS[1], '1', 'NX', 'EX', ARGV[2]) then
          redis.call('RPUSH', KEYS[2], ARGV[1])
          redis.call('LTRIM', KEYS[2], -tonumber(ARGV[3]), -1)
        end
        return 1
        """;

    public void Record(Guid viewerId, Guid viewedId)
    {
        if (viewerId == viewedId || viewerId == Guid.Empty || viewedId == Guid.Empty) return;
        try
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var day = IstTime.TodayIst(now);
            _ = redis.TryAsync(async db =>
            {
                await db.ScriptEvaluateAsync(Script,
                    [ProfileViewKeys.Mark(viewedId, viewerId, day), ProfileViewKeys.Queue],
                    [ProfileViewKeys.Item(viewedId, viewerId, day, now), (long)ProfileViewKeys.DedupeFor.TotalSeconds, ProfileViewKeys.QueueMax],
                    CommandFlags.FireAndForget);
                return true;
            }, false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "profileview.record_skipped");
        }
    }
}
