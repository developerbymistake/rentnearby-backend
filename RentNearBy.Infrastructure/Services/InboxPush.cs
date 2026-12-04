using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services;

// The one way to write a push together with its inbox row through the outbox.
public sealed class InboxPush(ApplicationDbContext db, IOutboxSignal? signal = null) : IInboxPush
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal const string WriteOnceSql = """
        WITH u AS (
          SELECT * FROM unnest(@ids, @users, @types, @titles, @bodies, @routes, @args, @keys, @payloads, @due)
            AS x(id, user_id, type, title, body, route, args, key, payload, due)
        ), n AS (
          INSERT INTO "NotificationEvents" ("Id", "TargetUserId", "Type", "Title", "Body", "ActionRoute", "ActionArgumentsJson", "CreatedAt")
          SELECT u.id, u.user_id, u.type, u.title, u.body, u.route, u.args::jsonb, now() FROM u
          WHERE EXISTS (SELECT 1 FROM "Users" x WHERE x."Id" = u.user_id)
          ON CONFLICT ("Id") DO NOTHING
          RETURNING "Id")
        INSERT INTO "OutboxMessages" ("Key", "Exchange", "RoutingKey", "Payload", "CreatedAt", "NextAttemptAt", "Attempts")
        SELECT u.key, @exchange, @routing, u.payload, now(), GREATEST(u.due, now()), 0
        FROM n JOIN u ON u.id = n."Id"
        ON CONFLICT ("Key") DO NOTHING
        """;

    // For an event that is new in this unit of work: adds the inbox row and its push to the context; the caller's SaveChanges
    // (inside its transaction) writes both. The row must not be saved yet. targetTokens: null = the tokens are looked up at
    // send time; a copy = send to these (taken before the tokens are deleted); an EMPTY copy = inbox row only, no push (a
    // lookup could reach a later sign-in). A repeated key fails the save: use StageOnceAsync where a repeat is possible.
    // Returns the outbox row, or null when there is no push.
    public static OutboxMessage? Stage(
        ApplicationDbContext db, NotificationEvent n, DateTime nowUtc, IReadOnlyList<string>? targetTokens = null,
        DateTime? expiresAtUtc = null, DateTime? dueAtUtc = null, string? key = null, IReadOnlyDictionary<string, string>? data = null)
    {
        if (n.Id == Guid.Empty) n.Id = Guid.NewGuid();
        if (n.CreatedAt == default) n.CreatedAt = nowUtc;
        db.NotificationEvents.Add(n);
        if (n.TargetUserId is not { } userId || targetTokens is { Count: 0 }) return null;

        var outboxKey = key ?? $"ev:{n.Id:N}";
        var message = new OutboxMessage
        {
            Key = outboxKey,
            Exchange = OutboxTargets.PushExchange,
            RoutingKey = OutboxTargets.PushRoutingKey,
            Payload = Serialize(new OutboxPushPayload(
                outboxKey, userId, n.Id, n.Title, n.Body, n.ActionRoute, n.ActionArgumentsJson, $"n:{n.Id:N}", 0, n.Type,
                Utc(expiresAtUtc), data, TargetTokens: targetTokens)),
            CreatedAt = nowUtc,
            NextAttemptAt = dueAtUtc ?? nowUtc,
        };
        db.OutboxMessages.Add(message);
        return message;
    }

    // The push payload of a StageOnceAsync row.
    public static OutboxPushPayload PayloadOf(InboxPushSpec spec)
    {
        var rowId = InboxPushKeys.RowId(spec.Key);
        return new OutboxPushPayload(
            spec.Key, spec.UserId, rowId, spec.Title, spec.Body, spec.Route, spec.ArgsJson, $"n:{rowId:N}", 0, spec.Type,
            Utc(spec.ExpiresAtUtc), spec.Data);
    }

    public Task<int> StageOnceAsync(IReadOnlyCollection<InboxPushSpec> rows, CancellationToken ct = default)
        => WriteOnceAsync(db, rows, ct);

    // StageOnceAsync for static code that holds the context.
    public static async Task<int> WriteOnceAsync(ApplicationDbContext db, IReadOnlyCollection<InboxPushSpec> rows, CancellationToken ct = default)
    {
        var list = rows.GroupBy(r => r.Key).Select(g => g.First()).ToList();
        if (list.Count == 0) return 0;
        var payloads = list.Select(PayloadOf).ToList();
        return await db.Database.ExecuteSqlRawAsync(WriteOnceSql,
        [
            ArrayOf("ids", NpgsqlDbType.Uuid, payloads.Select(p => p.NotificationId!.Value).ToArray()),
            ArrayOf("users", NpgsqlDbType.Uuid, list.Select(r => r.UserId).ToArray()),
            ArrayOf("types", NpgsqlDbType.Text, list.Select(r => r.Type).ToArray()),
            ArrayOf("titles", NpgsqlDbType.Text, list.Select(r => r.Title).ToArray()),
            ArrayOf("bodies", NpgsqlDbType.Text, list.Select(r => r.Body).ToArray()),
            ArrayOf("routes", NpgsqlDbType.Text, list.Select(r => r.Route).ToArray()),
            ArrayOf("args", NpgsqlDbType.Text, list.Select(r => r.ArgsJson).ToArray()),
            ArrayOf("keys", NpgsqlDbType.Text, list.Select(r => r.Key).ToArray()),
            ArrayOf("payloads", NpgsqlDbType.Text, payloads.Select(Serialize).ToArray()),
            // The epoch means "now".
            ArrayOf("due", NpgsqlDbType.TimestampTz, list.Select(r => Utc(r.DueAtUtc) ?? DateTime.UnixEpoch).ToArray()),
            new NpgsqlParameter("exchange", NpgsqlDbType.Varchar) { Value = OutboxTargets.PushExchange },
            new NpgsqlParameter("routing", NpgsqlDbType.Varchar) { Value = OutboxTargets.PushRoutingKey },
        ], ct);
    }

    public void Wake() => signal?.Wake();

    private static NpgsqlParameter ArrayOf(string name, NpgsqlDbType type, object value)
        => new(name, NpgsqlDbType.Array | type) { Value = value };

    private static string Serialize(OutboxPushPayload push) => JsonSerializer.Serialize(push, Json);

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
