using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Social;

// POST /social/feedback (frame P11). Text through PlainText (10..2000). One per user per 7 days: the claim of
// Users.LastFeedbackAt and the insert are ONE statement, so parallel sends give one row and a failed save keeps the week.
// A repeat of a SAVED send (same clientRequestId and text) is answered 200 by a Redis memo written only after the save.
public sealed class FeedbackService(
    ApplicationDbContext db, RedisGuarded redis, IRabbitMqPublisher? publisher = null, ILogger<FeedbackService>? logger = null)
{
    public static readonly TimeSpan MemoFor = TimeSpan.FromHours(24);

    public static string MemoKey(Guid userId, Guid clientRequestId) => $"fb:{userId:N}:{clientRequestId:N}";

    private static string MemoValue(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static readonly string InsertSql = $"""
        WITH claim AS (
            UPDATE "Users" SET "LastFeedbackAt" = now()
            WHERE "Id" = @me AND ("LastFeedbackAt" IS NULL OR "LastFeedbackAt" <= now() - interval '{OutingLimits.FeedbackEveryDays} days')
            RETURNING "Id"
        )
        INSERT INTO "UserFeedback" ("Id", "UserId", "Text", "AppVersion", "CreatedAt")
        SELECT @id, claim."Id", @text, @version, now() FROM claim
        """;

    public static DateTime NextAllowedAt(DateTime lastSentUtc)
        => DateTime.SpecifyKind(lastSentUtc, DateTimeKind.Utc).AddDays(OutingLimits.FeedbackEveryDays);

    public static object TooSoonData(DateTime lastSentUtc, DateTime nowUtc)
    {
        var nextAllowedAt = NextAllowedAt(lastSentUtc);
        return new { nextAllowedAt, retryAfterSeconds = RateLimitRetry.Seconds(nextAllowedAt, nowUtc) };
    }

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
        var key = MemoKey(me, request.ClientRequestId);
        var memo = MemoValue(text.Value!);
        if (await SavedBeforeAsync(key, memo)) return BuddyResult<object>.Success(new { });
        ct.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        // Not the request token: a client that gives up must not leave the write half known.
        var n = await db.Database.ExecuteSqlRawAsync(InsertSql,
        [
            SocialSql.Uuid("id", id), SocialSql.Uuid("me", me), SocialSql.Text("text", text.Value!),
            SocialSql.NullText("version", CleanVersion(appVersionHeader)),
        ], CancellationToken.None);
        if (n == 0)
        {
            // The same send may have been saved while this one waited on the row.
            if (await SavedBeforeAsync(key, memo)) return BuddyResult<object>.Success(new { });
            var last = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.LastFeedbackAt).FirstOrDefaultAsync(ct);
            return last is { } at
                ? BuddyResult<object>.Fail(SocialErrorTypes.FeedbackTooSoon, TooSoonData(at, DateTime.UtcNow))
                : BuddyResult<object>.Fail(SocialErrorTypes.ProfileRequired);
        }
        await redis.TryAsync(d => d.StringSetAsync(key, memo, MemoFor), false);
        if (publisher is not null)
            await FeedbackAdminPublisher.PublishAsync(publisher, new FeedbackAdminMessage { FeedbackId = id }, logger);
        return BuddyResult<object>.Success(new { });
    }

    private async Task<bool> SavedBeforeAsync(string key, string memo)
        => await redis.TryAsync(async d => (string?)await d.StringGetAsync(key) == memo, false);
}
