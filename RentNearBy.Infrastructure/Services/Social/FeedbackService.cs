using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Social;

// POST /social/feedback (frame P11) and the admin list. Text through PlainText (10..2000). At most 5 per rolling 24 h, counted in
// SQL inside the insert (a Redis flush never lifts it). A replayed clientRequestId is answered 200 by a Redis SET NX memo.
public sealed class FeedbackService(ApplicationDbContext db, RedisGuarded redis)
{
    public static readonly TimeSpan MemoFor = TimeSpan.FromHours(24);

    public static string MemoKey(Guid userId, Guid clientRequestId) => $"fb:{userId:N}:{clientRequestId:N}";

    internal static readonly string InsertSql = $"""
        INSERT INTO "UserFeedback" ("Id", "UserId", "Text", "AppVersion", "CreatedAt")
        SELECT gen_random_uuid(), @me, @text, @version, now()
        WHERE EXISTS (SELECT 1 FROM "Users" u WHERE u."Id" = @me)
          AND (SELECT count(*) FROM "UserFeedback" f WHERE f."UserId" = @me AND f."CreatedAt" > now() - interval '24 hours') < {OutingLimits.FeedbackPerDay}
        """;

    internal const string AdminPageSql = """
        SELECT f."Id", f."UserId", COALESCE(u."Name", '') AS "Name", f."Text", f."AppVersion", f."CreatedAt"
        FROM "UserFeedback" f JOIN "Users" u ON u."Id" = f."UserId"
        WHERE TRUE /*cursor*/
        ORDER BY f."CreatedAt" DESC, f."Id" DESC
        LIMIT @take
        """;

    private const string CursorFilter = """AND (f."CreatedAt", f."Id") < (@at, @id)""";

    public static string? CleanVersion(string? header)
    {
        var v = header?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        v = new string(v.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-').ToArray());
        return v.Length == 0 ? null : v.Length > OutingLimits.AppVersionMax ? v[..OutingLimits.AppVersionMax] : v;
    }

    public async Task<BuddyResult<object>> SendAsync(Guid me, FeedbackRequest request, string? appVersionHeader, CancellationToken ct = default)
    {
        var text = OutingFields.Feedback(request.Text);
        if (!text.Ok) return BuddyResult<object>.Fail(text.Error!.ErrorType, text.Error.Data);
        var first = await redis.TryAsync(d => d.StringSetAsync(MemoKey(me, request.ClientRequestId), 1, MemoFor, When.NotExists), true);
        if (!first) return BuddyResult<object>.Success(new { });
        var n = await db.Database.ExecuteSqlRawAsync(InsertSql,
        [
            SocialSql.Uuid("me", me), SocialSql.Text("text", text.Value), SocialSql.NullText("version", CleanVersion(appVersionHeader)),
        ], ct);
        if (n == 0)
        {
            await redis.TryAsync(d => d.KeyDeleteAsync(MemoKey(me, request.ClientRequestId)), false);
            return BuddyResult<object>.Fail(SocialErrorTypes.TooManyRequests);
        }
        return BuddyResult<object>.Success(new { });
    }

    public async Task<PageDto<AdminFeedbackRowDto>> AdminPageAsync((DateTime At, Guid Id)? cursor, int limit, CancellationToken ct = default)
    {
        var ps = new List<object> { SocialSql.Int("take", limit + 1) };
        if (cursor is { } c)
        {
            ps.Add(SocialSql.At("at", c.At));
            ps.Add(SocialSql.Uuid("id", c.Id));
        }
        var rows = await db.Database.SqlQueryRaw<AdminFeedbackRowDto>(AdminPageSql.Replace("/*cursor*/", cursor is null ? string.Empty : CursorFilter),
            ps.ToArray()).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        foreach (var r in page) r.CreatedAt = DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc); // batch-loop: in-memory, one page
        return new PageDto<AdminFeedbackRowDto>
        {
            Items = page,
            NextCursor = KeysetCursor.EncodeLast(page, rows.Count > limit, r => r.CreatedAt, r => r.Id),
        };
    }
}
