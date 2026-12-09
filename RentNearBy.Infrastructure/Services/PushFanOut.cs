using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services;

public sealed class FanOutCount
{
    public int Pages { get; set; }
    public int Users { get; set; }
}

// Broadcast and new job pushes: one outbox row per page of recipients, written by ONE statement on the caller's context and
// transaction. Each row is an OutboxPushPayload with UserIds; page n is due n * spacing seconds later. Tokens are looked up at send.
public static class PushFanOut
{
    private const string AllAudience = """
        SELECT DISTINCT d."UserId" AS id FROM "DeviceTokens" d WHERE d."IsValid"
        """;

    private const string SeekerAudience = """
        SELECT DISTINCT d."UserId" AS id FROM "DeviceTokens" d
          JOIN "Users" u ON u."Id" = d."UserId"
          WHERE d."IsValid" AND u."RoleId" = @role AND u."IsActive"
        """;

    private const string OfficialChatAudience = """
        SELECT DISTINCT d."UserId" AS id FROM "DeviceTokens" d
          JOIN "Users" u ON u."Id" = d."UserId"
          LEFT JOIN "OfficialChatReads" oc ON oc."UserId" = u."Id"
          WHERE d."IsValid" AND u."RoleId" = @role AND u."IsActive" AND COALESCE(oc."Muted", false) = false
        """;

    // userId is the empty id and notificationId is absent: UserIds names the recipients and kind names the type.
    private const string InsertPages = """
        INSERT INTO "OutboxMessages" ("Key", "Exchange", "RoutingKey", "Payload", "CreatedAt", "NextAttemptAt", "Attempts")
        SELECT @prefix || p.page, @exchange, @routing,
          jsonb_build_object('key', @prefix || p.page, 'userId', '00000000-0000-0000-0000-000000000000'::text,
            'title', @title, 'body', @body, 'route', @route, 'argsJson', @args, 'tag', @tag, 'attempt', 0, 'kind', @kind,
            'userIds', jsonb_agg(p.id ORDER BY p.id))::text,
          now(), now() + make_interval(secs => p.page * @spacing), 0
        FROM (SELECT r.id, ((row_number() OVER (ORDER BY r.id) - 1) / @size)::int AS page FROM r) p
        GROUP BY p.page
        ON CONFLICT ("Key") DO NOTHING
        """;

    internal const string NewJobSql = "WITH r AS (" + SeekerAudience + ")\n" + InsertPages;

    // The same people get the inbox row and the push.
    internal const string BroadcastSql = "WITH r AS (" + AllAudience + "),\n" + """
        i AS (
          INSERT INTO "NotificationEvents" ("Id", "TargetUserId", "Type", "Title", "Body", "ActionRoute", "ActionArgumentsJson", "CreatedAt")
          SELECT gen_random_uuid(), r.id, @kind, @title, @body, NULL, NULL, now() FROM r),
        o AS (
        """ + "\n" + InsertPages + "\n" + """
          RETURNING 1)
        SELECT (SELECT count(*) FROM o)::int AS "Pages", (SELECT count(*) FROM r)::int AS "Users"
        """;

    // The broadcast writes one inbox row per user in one statement: it gets more than the 10 s of a request statement.
    // Not measured on a real database (DEPLOY_ONLY_TASKS.md).
    public const int BroadcastTimeoutSeconds = 60;

    internal const string OfficialChatSql = "WITH r AS (" + OfficialChatAudience + ")\n" + InsertPages;

    public static string OfficialChatKeyPrefix(Guid messageId) => $"oc:{messageId:N}:";

    public static string NewJobKeyPrefix(Guid jobId) => $"job:{jobId:N}:";

    // Returns the number of page rows written (a repeat of the same job writes none).
    public static Task<int> StageNewJobAsync(
        ApplicationDbContext db, Guid jobId, string title, string body, string route, string? argsJson, CancellationToken ct = default)
    {
        var parameters = Parameters(NewJobKeyPrefix(jobId), $"job:{jobId:N}", NotificationTypes.StayJobPosted, title, body, route, argsJson);
        parameters.Add(new NpgsqlParameter("role", NpgsqlDbType.Uuid) { Value = UserRoles.SeekerId });
        return db.Database.ExecuteSqlRawAsync(NewJobSql, parameters, ct);
    }

    public static async Task<int> StageOfficialChatAsync(ApplicationDbContext db, Guid messageId, string title, string body, CancellationToken ct = default)
    {
        var parameters = Parameters(OfficialChatKeyPrefix(messageId), $"oc:{messageId:N}", NotificationTypes.Broadcast, title, body, OfficialChatRules.PushRoute, null);
        parameters.Add(new NpgsqlParameter("role", NpgsqlDbType.Uuid) { Value = UserRoles.SeekerId });
        // The same wide audience statement as the broadcast: its timeout, and the pooled context gets its own back.
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(BroadcastTimeoutSeconds);
        try
        {
            return await db.Database.ExecuteSqlRawAsync(OfficialChatSql, parameters, ct);
        }
        finally
        {
            db.Database.SetCommandTimeout(previous);
        }
    }

    public static async Task<FanOutCount> StageBroadcastAsync(
        ApplicationDbContext db, Guid broadcastId, string title, string body, CancellationToken ct = default)
    {
        // The page keys of InboxPushKeys.BroadcastPage.
        var parameters = Parameters($"bc:{broadcastId:N}:", $"bc:{broadcastId:N}", NotificationTypes.Broadcast, title, body, null, null);
        // The context is pooled: put its own timeout back.
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(BroadcastTimeoutSeconds);
        try
        {
            return (await db.Database.SqlQueryRaw<FanOutCount>(BroadcastSql, parameters.ToArray<object>()).ToListAsync(ct))[0];
        }
        finally
        {
            db.Database.SetCommandTimeout(previous);
        }
    }

    private static List<NpgsqlParameter> Parameters(
        string prefix, string tag, string kind, string title, string body, string? route, string? argsJson)
    {
        static NpgsqlParameter Text(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };
        return
        [
            Text("prefix", prefix), Text("tag", tag), Text("kind", kind), Text("title", title), Text("body", body),
            Text("route", route), Text("args", argsJson),
            new NpgsqlParameter("exchange", NpgsqlDbType.Varchar) { Value = OutboxTargets.PushExchange },
            new NpgsqlParameter("routing", NpgsqlDbType.Varchar) { Value = OutboxTargets.PushRoutingKey },
            new NpgsqlParameter("size", NpgsqlDbType.Integer) { Value = OutboxTargets.FanOutPageSize },
            new NpgsqlParameter("spacing", NpgsqlDbType.Integer) { Value = OutboxTargets.FanOutPageSpacingSeconds },
        ];
    }
}
