using Microsoft.EntityFrameworkCore;
using Npgsql;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

public sealed class OfficialChatService(ApplicationDbContext db)
{
    internal static string VisibleAt(string joinedAt, string alias = "o") => $"""
        CASE WHEN {alias}."IsWelcome"
            THEN ({alias}."AudienceFrom" IS NULL OR {alias}."AudienceFrom" <= {joinedAt})
             AND ({alias}."SupersededAt" IS NULL OR {alias}."SupersededAt" > {joinedAt})
            ELSE {alias}."CreatedAt" >= {joinedAt} END
        """;

    internal static string VisibleRows(string user) => $"""
        (SELECT w.* FROM "OfficialChatMessages" w
           WHERE w."IsWelcome" AND w."DeletedAt" IS NULL
             AND EXISTS (SELECT 1 FROM "Users" j WHERE j."Id" = {user} AND {VisibleAt("j.\"CreatedAt\"", "w")})
         UNION ALL
         SELECT m.* FROM "OfficialChatMessages" m
           WHERE NOT m."IsWelcome" AND m."DeletedAt" IS NULL
             AND m."CreatedAt" >= (SELECT j."CreatedAt" FROM "Users" j WHERE j."Id" = {user}))
        """;

    internal static string UnreadOf(string user) => $"""
        (SELECT count(*) FROM (SELECT 1 FROM {VisibleRows(user)} o
           WHERE o."Seq" > COALESCE((SELECT r."LastReadSeq" FROM "OfficialChatReads" r WHERE r."UserId" = {user}), 0)
           LIMIT {OfficialChatRules.UnreadCap}) c)::int
        """;

    internal static readonly string UnreadManySql = $"""
        SELECT u."Id" AS "UserId", {UnreadOf("u.\"Id\"")} AS "Count"
        FROM "Users" u WHERE u."Id" = ANY(@users) AND {ActiveSeeker("u")}
        """;

    internal static readonly string LatestSql = $"""
        SELECT o."Seq", o."Body", o."LinkUrl", o."CreatedAt", o."IsWelcome" FROM {VisibleRows("@me")} o
        WHERE o."Seq" < @before
        ORDER BY o."Seq" DESC LIMIT @take
        """;

    internal static readonly string AfterSql = $"""
        SELECT o."Seq", o."Body", o."LinkUrl", o."CreatedAt", o."IsWelcome" FROM {VisibleRows("@me")} o
        WHERE o."Seq" > @after
        ORDER BY o."Seq" ASC LIMIT @take
        """;

    internal static readonly string MetaSql = $"""
        SELECT COALESCE((SELECT r."LastReadSeq" FROM "OfficialChatReads" r WHERE r."UserId" = @me), 0) AS "LastReadSeq",
               COALESCE((SELECT r."Muted" FROM "OfficialChatReads" r WHERE r."UserId" = @me), false) AS "Muted",
               (SELECT max(o."Seq") FROM {VisibleRows("@me")} o) AS "MaxSeq"
        """;

    internal const string ReadSql = """
        INSERT INTO "OfficialChatReads" ("UserId", "LastReadSeq", "Muted")
        VALUES (@me, GREATEST(0, LEAST(@seq, COALESCE((SELECT max(m."Seq") FROM "OfficialChatMessages" m), 0))), false)
        ON CONFLICT ("UserId") DO UPDATE
          SET "LastReadSeq" = GREATEST("OfficialChatReads"."LastReadSeq", EXCLUDED."LastReadSeq")
        """;

    internal const string MuteSql = """
        INSERT INTO "OfficialChatReads" ("UserId", "LastReadSeq", "Muted") VALUES (@me, 0, @muted)
        ON CONFLICT ("UserId") DO UPDATE SET "Muted" = EXCLUDED."Muted"
        """;

    internal const string EnsureWelcomeSql = """
        INSERT INTO "OfficialChatMessages" ("Body", "IsWelcome")
        SELECT @body, true WHERE NOT EXISTS (SELECT 1 FROM "OfficialChatMessages" w WHERE w."IsWelcome" AND w."SupersededAt" IS NULL)
        ON CONFLICT DO NOTHING
        """;

    internal const string WelcomeLockSql = "SELECT pg_advisory_xact_lock(hashtext('official_chat_welcome'))";

    // Seq is an identity value taken at insert, committed later. One global lock held to the commit makes the seqs commit in
    // order, so a reader past N never misses a lower seq. Always taken after the welcome and per-admin locks.
    internal const string SeqLockSql = "SELECT pg_advisory_xact_lock(hashtext('official_chat_seq'))";

    internal const string CurrentWelcomeSql = """
        SELECT w."Id", w."Body", w."CreatedAt" FROM "OfficialChatMessages" w WHERE w."IsWelcome" AND w."SupersededAt" IS NULL
        """;

    internal const string SupersedeWelcomeSql = """
        UPDATE "OfficialChatMessages" SET "SupersededAt" = now() WHERE "IsWelcome" AND "SupersededAt" IS NULL RETURNING "Id" AS "Value"
        """;

    internal const string InsertWelcomeSql = """
        INSERT INTO "OfficialChatMessages" ("Body", "IsWelcome", "AudienceFrom")
        VALUES (@body, true, CASE WHEN @replacing THEN now() END) RETURNING "Id" AS "Value"
        """;

    internal static readonly string SendSql = $"""
        INSERT INTO "OfficialChatMessages" ("Body", "LinkUrl", "CreatedByAdminId", "PushSent", "RecipientsAtSend")
        SELECT @body, @link, @admin, @push, (SELECT count(*) FROM "Users" u WHERE {ActiveSeeker("u")})::int
        RETURNING "Id", "Seq"
        """;

    internal const int DuplicateWindowSeconds = 10;

    internal const string SendLockSql = "SELECT pg_advisory_xact_lock(hashtext('official_chat_send:' || @admin::text))";

    internal const string RecentDuplicateSql = """
        SELECT EXISTS (SELECT 1 FROM "OfficialChatMessages" m
            WHERE m."CreatedByAdminId" = @admin AND NOT m."IsWelcome" AND m."DeletedAt" IS NULL
              AND m."Body" = @body AND m."LinkUrl" IS NOT DISTINCT FROM @link
              AND m."CreatedAt" > now() - (@window * interval '1 second')) AS "Value"
        """;

    internal const string DeleteSql = """
        UPDATE "OfficialChatMessages" SET "DeletedAt" = now()
        WHERE "Id" = @id AND "DeletedAt" IS NULL AND NOT "IsWelcome" RETURNING "Seq" AS "Value"
        """;

    internal const string DeleteStateSql = """
        SELECT o."IsWelcome", (o."DeletedAt" IS NOT NULL) AS "Deleted" FROM "OfficialChatMessages" o WHERE o."Id" = @id
        """;

    internal static readonly string HistorySql = $"""
        WITH page AS (
            SELECT o.* FROM "OfficialChatMessages" o
            WHERE o."DeletedAt" IS NULL AND o."SupersededAt" IS NULL AND o."Seq" < @before
            ORDER BY o."Seq" DESC LIMIT @take),
        rd AS MATERIALIZED (
            SELECT r."LastReadSeq", j."CreatedAt" AS "JoinedAt" FROM "OfficialChatReads" r JOIN "Users" j ON j."Id" = r."UserId"
            WHERE r."LastReadSeq" >= COALESCE((SELECT min(p."Seq") FROM page p), 0))
        SELECT o."Id", o."Seq", o."Body", o."LinkUrl", o."CreatedAt", o."IsWelcome", o."PushSent", o."RecipientsAtSend",
               COALESCE(a."Name", a."Email") AS "SentBy",
               (SELECT count(*) FROM rd WHERE rd."LastReadSeq" >= o."Seq" AND {VisibleAt("rd.\"JoinedAt\"")})::int AS "ReadCount"
        FROM page o
        LEFT JOIN "Admins" a ON a."Id" = o."CreatedByAdminId"
        ORDER BY o."Seq" DESC
        """;

    public async Task<OfficialChatPageDto> PageAsync(Guid me, long? beforeSeq, long? afterSeq, int limit, CancellationToken ct = default)
    {
        var take = limit + 1;
        List<MessageRow> rows;
        if (afterSeq is { } after)
            rows = await db.Database.SqlQueryRaw<MessageRow>(AfterSql, Uuid("me", me), Long("after", Math.Max(0, after)), Int("take", take)).ToListAsync(ct);
        else
            rows = await db.Database.SqlQueryRaw<MessageRow>(LatestSql, Uuid("me", me), Long("before", beforeSeq is { } b && b > 0 ? b : long.MaxValue),
                Int("take", take)).ToListAsync(ct);
        var more = rows.Count > limit;
        var page = rows.Take(limit).ToList();
        if (afterSeq is null) page.Reverse();
        var meta = (await db.Database.SqlQueryRaw<MetaRow>(MetaSql, Uuid("me", me)).ToListAsync(ct))[0];
        return new OfficialChatPageDto
        {
            Items = page.Select(r => new OfficialChatMessageDto
            {
                Seq = r.Seq, Body = r.Body, LinkUrl = r.LinkUrl, CreatedAt = Utc(r.CreatedAt), IsWelcome = r.IsWelcome,
            }).ToList(),
            HasMore = more, LastReadSeq = meta.LastReadSeq, Muted = meta.Muted, MaxSeq = meta.MaxSeq,
        };
    }

    public async Task MarkReadAsync(Guid me, long seq, CancellationToken ct = default)
        => await db.Database.ExecuteSqlRawAsync(ReadSql, [Uuid("me", me), Long("seq", seq)], ct);

    public async Task SetMutedAsync(Guid me, bool muted, CancellationToken ct = default)
        => await db.Database.ExecuteSqlRawAsync(MuteSql, [Uuid("me", me), Bool("muted", muted)], ct);

    public static async Task<Dictionary<Guid, int>> UnreadManyAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> users, CancellationToken ct = default)
    {
        if (users.Count == 0) return [];
        var rows = await db.Database.SqlQueryRaw<UnreadRow>(UnreadManySql, Uuids("users", users.Distinct().ToArray())).ToListAsync(ct);
        return rows.ToDictionary(r => r.UserId, r => r.Count);
    }

    public async Task EnsureWelcomeAsync(CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(WelcomeLockSql, ct);
        await db.Database.ExecuteSqlRawAsync(SeqLockSql, ct);
        await db.Database.ExecuteSqlRawAsync(EnsureWelcomeSql, [Text("body", OfficialChatRules.DefaultWelcome)], ct);
    }

    public async Task<bool> IsRecentDuplicateAsync(string body, string? link, Guid admin, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(SendLockSql, [Uuid("admin", admin)], ct);
        return (await db.Database.SqlQueryRaw<bool>(RecentDuplicateSql,
            Uuid("admin", admin), Text("body", body), NullText("link", link), Int("window", DuplicateWindowSeconds)).ToListAsync(ct))[0];
    }

    public async Task<(Guid Id, long Seq)> InsertAsync(string body, string? link, Guid? admin, bool push, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(SeqLockSql, ct);
        var row = (await db.Database.SqlQueryRaw<SentRow>(SendSql,
            Text("body", body), NullText("link", link), NullUuid("admin", admin), Bool("push", push)).ToListAsync(ct))[0];
        return (row.Id, row.Seq);
    }

    internal const string MarkPushSentSql = """
        UPDATE "OfficialChatMessages" SET "PushSent" = true WHERE "Id" = @id
        """;

    public Task MarkPushSentAsync(Guid id, CancellationToken ct = default)
        => db.Database.ExecuteSqlRawAsync(MarkPushSentSql, [Uuid("id", id)], ct);

    public async Task<Guid> EditWelcomeAsync(string body, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(WelcomeLockSql, ct);
        await db.Database.ExecuteSqlRawAsync(SeqLockSql, ct);
        var replacing = (await db.Database.SqlQueryRaw<Guid>(SupersedeWelcomeSql).ToListAsync(ct)).Count > 0;
        return (await db.Database.SqlQueryRaw<Guid>(InsertWelcomeSql, Text("body", body), Bool("replacing", replacing)).ToListAsync(ct))[0];
    }

    public enum DeleteOutcome { Deleted, AlreadyDeleted, IsWelcome, NotFound }

    public async Task<(DeleteOutcome Outcome, long Seq)> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var seqs = await db.Database.SqlQueryRaw<long>(DeleteSql, Uuid("id", id)).ToListAsync(ct);
        if (seqs.Count > 0) return (DeleteOutcome.Deleted, seqs[0]);
        var state = (await db.Database.SqlQueryRaw<DeleteStateRow>(DeleteStateSql, Uuid("id", id)).ToListAsync(ct)).FirstOrDefault();
        return state is null ? (DeleteOutcome.NotFound, 0)
            : state.IsWelcome ? (DeleteOutcome.IsWelcome, 0)
            : (DeleteOutcome.AlreadyDeleted, 0);
    }

    public async Task<OfficialChatWelcomeDto?> CurrentWelcomeAsync(CancellationToken ct = default)
    {
        var row = (await db.Database.SqlQueryRaw<WelcomeRow>(CurrentWelcomeSql).ToListAsync(ct)).FirstOrDefault();
        return row is null ? null : new OfficialChatWelcomeDto { Id = row.Id, Body = row.Body, CreatedAt = Utc(row.CreatedAt) };
    }

    public async Task<OfficialChatAdminPageDto> HistoryAsync(long? beforeSeq, int limit, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<HistoryRow>(HistorySql,
            Long("before", beforeSeq is { } b && b > 0 ? b : long.MaxValue), Int("take", limit + 1)).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        return new OfficialChatAdminPageDto
        {
            Items = page.Select(r => new OfficialChatAdminItemDto
            {
                Id = r.Id, Seq = r.Seq, Body = r.Body, LinkUrl = r.LinkUrl, CreatedAt = Utc(r.CreatedAt), IsWelcome = r.IsWelcome,
                PushSent = r.PushSent, RecipientsAtSend = r.RecipientsAtSend, ReadCount = r.ReadCount, SentBy = r.SentBy,
            }).ToList(),
            NextBeforeSeq = rows.Count > limit ? page[^1].Seq : null,
        };
    }

    private sealed class MessageRow
    {
        public long Seq { get; set; }
        public string Body { get; set; } = string.Empty;
        public string? LinkUrl { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsWelcome { get; set; }
    }

    private sealed class MetaRow
    {
        public long LastReadSeq { get; set; }
        public bool Muted { get; set; }
        public long? MaxSeq { get; set; }
    }

    private sealed class UnreadRow
    {
        public Guid UserId { get; set; }
        public int Count { get; set; }
    }

    private sealed class SentRow
    {
        public Guid Id { get; set; }
        public long Seq { get; set; }
    }

    private sealed class WelcomeRow
    {
        public Guid Id { get; set; }
        public string Body { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }

    private sealed class DeleteStateRow
    {
        public bool IsWelcome { get; set; }
        public bool Deleted { get; set; }
    }

    private sealed class HistoryRow
    {
        public Guid Id { get; set; }
        public long Seq { get; set; }
        public string Body { get; set; } = string.Empty;
        public string? LinkUrl { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsWelcome { get; set; }
        public bool PushSent { get; set; }
        public int RecipientsAtSend { get; set; }
        public int ReadCount { get; set; }
        public string? SentBy { get; set; }
    }
}
