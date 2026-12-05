using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// The durable (recipient, creator, IST day of creation) key in FriendPostSends keeps retries and two instances from telling twice.
public sealed class FriendPostJob(ApplicationDbContext db, INoticeWriter notices, TimeProvider clock, ILogger<FriendPostJob> logger)
    : IBuddyFeatureJob
{
    public const int PostsPerChunk = 20;
    public const int MaxChunksPerRun = 50;
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    public string Name => "friend-post-notices";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public TimeOnly? DailyAtIst => null;

    internal static readonly string ChunkSql = $"""
        WITH posts AS MATERIALIZED (
          SELECT t."Id", t."OwnerUserId", t."Kind", t."CreatedAt", (t."CreatedAt" AT TIME ZONE 'Asia/Kolkata')::date AS day,
                 ({OutingSql.ListOpen("t")} AND t."CreatedAt" >= @stale) AS sendable
          FROM "Trips" t
          WHERE t."FriendsNotifiedAt" IS NULL AND t."Visibility" IN ('{OutingVisibilities.Public}', '{OutingVisibilities.Friends}')
          ORDER BY t."CreatedAt"
          LIMIT {PostsPerChunk}
          FOR NO KEY UPDATE SKIP LOCKED),
        links AS MATERIALIZED (
          SELECT p."Id", p."OwnerUserId", p."Kind", p."CreatedAt", p.day, fl."FriendUserId", o."Name" AS owner_name
          FROM posts p
          JOIN "Users" o ON o."Id" = p."OwnerUserId" AND {ActiveSeeker("o")}
          JOIN {FriendSql.Friendships} fl ON fl."UserId" = p."OwnerUserId"
          WHERE p.sendable
          FOR KEY SHARE OF fl SKIP LOCKED),
        cand AS MATERIALIZED (
          SELECT DISTINCT ON (l."FriendUserId", l."OwnerUserId", l.day)
                 l."FriendUserId" AS recipient, l."OwnerUserId" AS creator, l.day, l."Id" AS trip, l."Kind" AS kind, l.owner_name
          FROM links l
          JOIN "Users" u ON u."Id" = l."FriendUserId" AND {ActiveSeeker("u")}
          WHERE {OutingSql.NotBlocked("l", "l.\"FriendUserId\"")}
            AND {OutingSql.NoBlockWithMembers("l", "l.\"FriendUserId\"")}
            AND NOT EXISTS (SELECT 1 FROM "TripMembers" m WHERE m."TripId" = l."Id" AND m."UserId" = l."FriendUserId")
            AND NOT EXISTS (SELECT 1 FROM "TripJoinRequests" r WHERE r."RequesterId" = l."FriendUserId" AND r."TripId" = l."Id")
          ORDER BY l."FriendUserId", l."OwnerUserId", l.day, l."CreatedAt", l."Id"),
        sent AS (
          INSERT INTO "FriendPostSends" ("RecipientId", "CreatorId", "DayIst", "TripId", "CreatedAt")
          SELECT c.recipient, c.creator, c.day, c.trip, @now FROM cand c
          ORDER BY c.recipient, c.creator, c.day
          ON CONFLICT ("RecipientId", "CreatorId", "DayIst") DO NOTHING
          RETURNING "RecipientId", "CreatorId", "DayIst", "TripId"),
        bell AS (
          INSERT INTO "UserNotices" ("Id", "UserId", "Kind", "TripId", "ActorUserId", "RefId", "Amount", "Count", "CreatedAt", "UpdatedAt")
          SELECT gen_random_uuid(), s."RecipientId", '{NoticeKinds.FriendPosted}', s."TripId", s."CreatorId", NULL, NULL, 1, @now, @now
          FROM sent s
          ON CONFLICT ("UserId", "Kind", "TripId") DO NOTHING),
        done AS (
          UPDATE "Trips" t SET "FriendsNotifiedAt" = @now FROM posts p WHERE t."Id" = p."Id"),
        told AS (
          SELECT s."RecipientId", s."CreatorId", s."DayIst", s."TripId", c.kind, c.owner_name,
                 COALESCE(pr."NotifyPlanUpdates", true) AS push
          FROM sent s
          JOIN cand c ON c.recipient = s."RecipientId" AND c.creator = s."CreatorId" AND c.day = s."DayIst"
          LEFT JOIN "UserProfiles" pr ON pr."UserId" = s."RecipientId")
        SELECT (SELECT count(*) FROM posts)::int AS "Posts", d."RecipientId", d."CreatorId", d."DayIst", d."TripId",
               d.kind AS "Kind", d.owner_name AS "CreatorName", d.push AS "Push",
               {NoticeReader.PlaceOf("tt")} AS "Place", tt."Title" AS "Title"
        FROM (SELECT 1) one LEFT JOIN told d ON true LEFT JOIN "Trips" tt ON tt."Id" = d."TripId"
        """;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var told = 0;
        for (var chunk = 0; chunk < MaxChunksPerRun; chunk++) // batch-loop: one transaction per 20 outings
        {
            var rows = await PgRetry.OnceAsync(db, ChunkAsync, ct, logger); // batch-loop
            var sent = rows.Where(r => r.RecipientId is not null).ToList();
            told += sent.Count;
            if (sent.Any(r => r.Push == true)) notices.Wake();
            if (rows[0].Posts < PostsPerChunk) break;
        }
        if (told > 0) logger.LogInformation("social.friendpost {Told}", told);
        return told;
    }

    private async Task<List<ChunkRow>> ChunkAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockTimeout.SetAsync(db, ct);
        var rows = await db.Database.SqlQueryRaw<ChunkRow>(ChunkSql, At("now", now), At("stale", now - MaxAge)).ToListAsync(ct);
        await notices.PushAsync(rows.Where(r => r.RecipientId is not null && r.Push == true)
            .Select(r => FriendPostPushCopy.Posted(r.RecipientId!.Value, r.CreatorId!.Value, r.TripId!.Value, r.Kind!, r.CreatorName, r.DayIst!.Value, r.Place, r.Title))
            .ToList(), ct);
        await tx.CommitAsync(ct);
        return rows;
    }

    public sealed class ChunkRow
    {
        public int Posts { get; set; }
        public Guid? RecipientId { get; set; }
        public Guid? CreatorId { get; set; }
        public DateOnly? DayIst { get; set; }
        public Guid? TripId { get; set; }
        public string? Kind { get; set; }
        public string? CreatorName { get; set; }
        public bool? Push { get; set; }
        public string? Place { get; set; }
        public string? Title { get; set; }
    }
}
