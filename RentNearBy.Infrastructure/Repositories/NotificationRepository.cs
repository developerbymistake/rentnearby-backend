using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Repositories;

public class NotificationRepository(ApplicationDbContext context)
    : Repository<NotificationEvent>(context), INotificationRepository
{
    private static readonly string[] TravellerTypes = [.. TravellerOnly.NotificationTypes];

    private IQueryable<NotificationEvent> ForUser(Guid userId, bool seeker)
    {
        var query = _context.NotificationEvents.AsNoTracking().Where(n => n.TargetUserId == userId);
        return seeker ? query : query.Where(n => !TravellerTypes.Contains(n.Type));
    }

    public Task<(IReadOnlyList<NotificationListItem> Items, bool HasMore)> GetPagedForUserAsync(
        Guid userId, bool seeker, int page, int pageSize)
        => PageAsync(ForUser(userId, seeker), userId, (page - 1) * pageSize, pageSize);

    // Seek page on (CreatedAt DESC, Id DESC): rows strictly after the cursor, so new rows at the head never
    // repeat a row on a later page.
    public Task<(IReadOnlyList<NotificationListItem> Items, bool HasMore)> GetForUserAfterCursorAsync(
        Guid userId, bool seeker, DateTime? afterAt, Guid? afterId, int pageSize)
    {
        var query = ForUser(userId, seeker);
        if (afterAt is { } at && afterId is { } id)
            query = query.Where(n => n.CreatedAt <= at && (n.CreatedAt < at || n.Id.CompareTo(id) < 0));
        return PageAsync(query, userId, 0, pageSize);
    }

    private async Task<(IReadOnlyList<NotificationListItem> Items, bool HasMore)> PageAsync(
        IQueryable<NotificationEvent> query, Guid userId, int skip, int pageSize)
    {
        var take = pageSize + 1;
        var readUpTo = await ReadUpToAsync(userId);
        var items = await query
            .OrderByDescending(n => n.CreatedAt)
            .ThenByDescending(n => n.Id)
            .Skip(skip)
            .Take(take)
            .Select(n => new NotificationListItem(
                n,
                (readUpTo != null && n.CreatedAt <= readUpTo)
                || _context.NotificationReads.Any(r => r.NotificationId == n.Id && r.UserId == userId)))
            .ToListAsync();

        var hasMore = items.Count > pageSize;
        return (hasMore ? items.Take(pageSize).ToList().AsReadOnly() : items.AsReadOnly(), hasMore);
    }

    // Range scan of (TargetUserId, CreatedAt) bounded to the tail after the watermark, not every row ever sent.
    public async Task<int> GetUnreadCountAsync(Guid userId, bool seeker)
    {
        var readUpTo = await ReadUpToAsync(userId);
        var query = ForUser(userId, seeker);
        if (readUpTo is { } w) query = query.Where(n => n.CreatedAt > w);
        return await query.CountAsync(n => !_context.NotificationReads.Any(r => r.NotificationId == n.Id && r.UserId == userId));
    }

    private async Task<DateTime?> ReadUpToAsync(Guid userId)
        => await _context.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => EF.Property<DateTime?>(u, NotificationInbox.ReadUpToProperty))
            .FirstOrDefaultAsync();

    public async Task<int> MarkReadAsync(Guid notificationId, Guid userId)
        => await _context.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO ""NotificationReads"" (""UserId"", ""NotificationId"", ""ReadAt"")
            SELECT {userId}, ""Id"", now()
            FROM ""NotificationEvents""
            WHERE ""Id"" = {notificationId} AND (""TargetUserId"" = {userId} OR ""TargetUserId"" IS NULL)
            ON CONFLICT (""UserId"", ""NotificationId"") DO NOTHING");

    // NotificationWatermark in one statement on the database clock: the watermark moves to now() - SettleSeconds (never
    // back) and the rows this statement sees newer than it get their own read row (a short tail, not the whole inbox).
    public async Task<int> MarkAllReadAsync(Guid userId, bool seeker)
        => seeker ? await MarkAllReadSeekerAsync(userId) : await MarkVisibleReadAsync(userId);

    private async Task<int> MarkAllReadSeekerAsync(Guid userId)
        => await _context.Database.ExecuteSqlInterpolatedAsync($"""
            WITH w AS (SELECT now() - make_interval(secs => {NotificationWatermark.SettleSeconds}) AS at),
            tail AS (
                INSERT INTO "NotificationReads" ("UserId", "NotificationId", "ReadAt")
                SELECT {userId}, n."Id", now()
                FROM "NotificationEvents" n, w
                WHERE n."TargetUserId" = {userId} AND n."CreatedAt" > w.at
                ON CONFLICT ("UserId", "NotificationId") DO NOTHING
                RETURNING 1)
            UPDATE "Users" u SET "NotificationsReadUpTo" = w.at
            FROM w
            WHERE u."Id" = {userId} AND (u."NotificationsReadUpTo" IS NULL OR u."NotificationsReadUpTo" < w.at)
            """);

    // Not a seeker: the watermark would also mark the hidden traveller rows read, so only the visible rows newer than the
    // current watermark get a read row (the same unread tail the count reads).
    private async Task<int> MarkVisibleReadAsync(Guid userId)
        => await _context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NotificationReads" ("UserId", "NotificationId", "ReadAt")
            SELECT {userId}, n."Id", now()
            FROM "NotificationEvents" n
            JOIN "Users" u ON u."Id" = {userId}
            WHERE n."TargetUserId" = {userId} AND n."Type" <> ALL({TravellerTypes})
              AND (u."NotificationsReadUpTo" IS NULL OR n."CreatedAt" > u."NotificationsReadUpTo")
            ON CONFLICT ("UserId", "NotificationId") DO NOTHING
            """);

    // A repeating alert keeps one inbox row: older rows of this type for this enquiry go (their reads cascade).
    public async Task<int> DeleteSupersededAsync(Guid userId, string type, Guid enquiryId, Guid keepId)
    {
        var probe = JsonSerializer.Serialize(new { enquiryId });
        return await _context.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "NotificationEvents"
            WHERE "TargetUserId" = {userId} AND "Type" = {type} AND "Id" <> {keepId}
              AND "ActionArgumentsJson" @> {probe}::jsonb
            """);
    }

    // Retention: at most `batch` of the oldest rows per call (ix_notificationevents_created); reads cascade.
    public async Task<int> PurgeOlderThanAsync(DateTime cutoffUtc, int batch)
        => await _context.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "NotificationEvents"
            WHERE "Id" IN (SELECT "Id" FROM "NotificationEvents" WHERE "CreatedAt" < {cutoffUtc} ORDER BY "CreatedAt" LIMIT {batch})
            """);

    // NotificationRead rows go with their event via the cascade FK.
    public async Task<int> DeleteByActionRouteForUserAsync(Guid userId, string actionRoute)
        => await _context.NotificationEvents
            .Where(n => n.TargetUserId == userId && n.ActionRoute == actionRoute)
            .ExecuteDeleteAsync();

    // Range of (TargetUserId, CreatedAt, Id); a broadcast row (TargetUserId null) is never deleted for one reader.
    public async Task<int> ClearForUserAsync(Guid userId, bool seeker)
    {
        var rows = _context.NotificationEvents.Where(n => n.TargetUserId == userId);
        if (!seeker) rows = rows.Where(n => !TravellerTypes.Contains(n.Type));
        return await rows.ExecuteDeleteAsync();
    }
}
