using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Infrastructure.Services.TaxiRequests;

namespace RentNearBy.Infrastructure.Services.Friends;

// Friend lists, unfriend, the blocks list and the block context. Every read is ONE keyset statement, projection only.
public sealed class FriendListService(ApplicationDbContext db, IBuddyLiveHints hints, PlusPlans plusPlans, ILogger<FriendListService> logger)
{
    internal static readonly string ReceivedSql = $"""
        SELECT r."Id" AS "RequestId", r."CreatedAt", {FriendDb.PersonColumns("u", "p")}
        FROM {FriendSql.FriendRequests} r
        JOIN "Users" u ON u."Id" = r."FromUserId"
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE r."ToUserId" = @me AND r."Status" = '{FriendRequestStatuses.Pending}' AND r."ExpiresAt" > now()
          AND u."IsActive" AND u."RoleId" = {TravellerOnly.SeekerRoleSql}
          /*cursor*/
        ORDER BY r."CreatedAt" DESC, r."Id" DESC
        LIMIT @take
        """;

    internal static readonly string SentSql = $"""
        SELECT r."Id" AS "RequestId", r."CreatedAt", r."ExpiresAt", now() AS "Now", {FriendDb.PersonColumns("u", "p")}
        FROM {FriendSql.FriendRequests} r
        JOIN "Users" u ON u."Id" = r."ToUserId" AND u."IsActive" AND u."RoleId" = {TravellerOnly.SeekerRoleSql}
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE r."FromUserId" = @me
          AND (r."Status" IN ('{FriendRequestStatuses.Pending}', '{FriendRequestStatuses.Declined}', '{FriendRequestStatuses.Expired}')
               OR (r."Status" = '{FriendRequestStatuses.ClosedByBlock}' AND r."BlockedSender"))
          AND r."ExpiresAt" > now() - {FriendDb.Days(FriendLimits.EndedSentShownFor)}
          AND r."CreatedAt" > now() - {FriendDb.Days(FriendLimits.RequestExpiry + FriendLimits.EndedSentShownFor)}
          /*cursor*/
        ORDER BY r."CreatedAt" DESC, r."Id" DESC
        LIMIT @take
        """;

    private const string CursorFilter = """AND (r."CreatedAt", r."Id") < (@at, @id)""";

    // Name order; q = a name prefix (index-assisted only through the PK range, at most 500 rows per user).
    internal static readonly string FriendsSql = $"""
        SELECT lower(COALESCE(u."Name", '')) AS "LowerName", f."CreatedAt" AS "Since", u."Username", {FriendDb.PersonColumns("u", "p")}
        FROM {FriendSql.Friendships} f
        JOIN "Users" u ON u."Id" = f."FriendUserId" AND u."IsActive" AND u."RoleId" = {TravellerOnly.SeekerRoleSql}
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE f."UserId" = @me AND (@q = '' OR lower(COALESCE(u."Name", '')) LIKE @q ESCAPE '\')
          /*cursor*/
        ORDER BY lower(COALESCE(u."Name", '')), f."FriendUserId"
        LIMIT @take
        """;

    private const string NameCursorFilter = """AND (lower(COALESCE(u."Name", '')), f."FriendUserId") > (@name, @id)""";

    // No username: it goes only to friends, and a block ends the friendship in the same transaction.
    internal const string BlocksSql = """
        SELECT ub."BlockedId" AS "UserId", ub."Id" AS "BlockId", ub."CreatedAt" AS "BlockedAt", COALESCE(u."Name", '') AS "Name",
               u."ProfilePhotoUrl" AS "PhotoUrl",
               (SELECT count(*) FROM "UserBlocks" c WHERE c."BlockerId" = @me)::int AS "Total"
        FROM "UserBlocks" ub JOIN "Users" u ON u."Id" = ub."BlockedId"
        WHERE ub."BlockerId" = @me
          /*cursor*/
        ORDER BY ub."CreatedAt" DESC, ub."Id" DESC
        LIMIT @take
        """;

    private const string BlockCursorFilter = """AND (ub."CreatedAt", ub."Id") < (@at, @id)""";

    private static readonly string ContextPersonSql = $"""
        SELECT u."Id" AS "UserId", COALESCE(u."Name", '') AS "Name", u."ProfilePhotoUrl" AS "PhotoUrl",
               CASE WHEN {FriendSql.AreFriends("@me", "@him")} THEN u."Username" END AS "Username"
        FROM "Users" u
        WHERE u."Id" = @him AND u."IsActive"
          AND NOT EXISTS (SELECT 1 FROM "UserBlocks" ub WHERE ub."BlockerId" = @him AND ub."BlockedId" = @me)
        """;

    private static readonly string TripsInCommonSql = $"""
        SELECT t."Id" AS "TripId", t."Title", 'Owner'::text AS "MyRole", t."UpdatedAt"
        FROM "TripMembers" m JOIN "Trips" t ON t."Id" = m."TripId"
        WHERE m."UserId" = @him AND m."Status" = '{TripMemberStatuses.Joined}' AND t."OwnerUserId" = @me
        UNION ALL
        SELECT t."Id", t."Title", 'Viewer'::text, t."UpdatedAt"
        FROM "TripMembers" m JOIN "Trips" t ON t."Id" = m."TripId"
        WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Joined}' AND t."OwnerUserId" = @him
        ORDER BY "UpdatedAt" DESC
        LIMIT 20
        """;

    public async Task<PageDto<ReceivedFriendRequestDto>> ReceivedAsync(Guid me, (DateTime At, Guid Id)? cursor, int limit, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<ReceivedRow>(WithCursor(ReceivedSql, cursor is null ? null : CursorFilter),
            await KeysetParamsAsync(me, cursor, limit)).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var today = IstTime.TodayIst(DateTime.UtcNow);
        return new PageDto<ReceivedFriendRequestDto>
        {
            Items = page.Select(r => new ReceivedFriendRequestDto
            {
                RequestId = r.RequestId, CreatedAt = Utc(r.CreatedAt), Person = FriendDb.Person(r, today),
            }).ToList(),
            NextCursor = KeysetCursor.EncodeLast(page, rows.Count > limit, r => r.CreatedAt, r => r.RequestId),
        };
    }

    public async Task<PageDto<SentFriendRequestDto>> SentAsync(Guid me, (DateTime At, Guid Id)? cursor, int limit, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<SentRow>(WithCursor(SentSql, cursor is null ? null : CursorFilter),
            await KeysetParamsAsync(me, cursor, limit)).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var today = IstTime.TodayIst(DateTime.UtcNow);
        return new PageDto<SentFriendRequestDto>
        {
            Items = page.Select(r =>
            {
                var state = FriendRules.SentState(r.ExpiresAt, r.Now);
                return new SentFriendRequestDto
                {
                    RequestId = r.RequestId, Person = FriendDb.Person(r, today), State = state,
                    CreatedAt = Utc(r.CreatedAt), ExpiresAt = Utc(r.ExpiresAt), CanCancel = state == FriendSentStates.Waiting,
                };
            }).ToList(),
            NextCursor = KeysetCursor.EncodeLast(page, rows.Count > limit, r => r.CreatedAt, r => r.RequestId),
        };
    }

    // GET /friends?q&cursor. Friends see each other's username.
    public async Task<PageDto<FriendItemDto>> FriendsAsync(Guid me, string? q, (string LowerName, Guid Id)? cursor, int limit, CancellationToken ct = default)
    {
        var ps = new List<object>
        {
            FriendDb.Uuid("me", me), FriendDb.Int("take", limit + 1), await plusPlans.ParameterAsync(),
            FriendDb.Text("q", string.IsNullOrWhiteSpace(q) ? string.Empty : SocialSql.LikePrefix(q)),
        };
        if (cursor is { } c)
        {
            ps.Add(FriendDb.Text("name", c.LowerName));
            ps.Add(FriendDb.Uuid("id", c.Id));
        }
        var rows = await db.Database.SqlQueryRaw<FriendRow>(WithCursor(FriendsSql, cursor is null ? null : NameCursorFilter), ps.ToArray())
            .ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var last = page.LastOrDefault();
        var today = IstTime.TodayIst(DateTime.UtcNow);
        return new PageDto<FriendItemDto>
        {
            Items = page.Select(r => new FriendItemDto { Person = FriendDb.Person(r, today, r.Username), Since = Utc(r.Since) }).ToList(),
            NextCursor = rows.Count > limit && last is not null ? BuddyCursors.EncodeName(last.LowerName, last.UserId) : null,
        };
    }

    // Unfriend: both rows go (mutual), FriendCount -1 on both sides, no cooldown, idempotent. A Joined member of a friends
    // outing stays a member: only the friend-of-owner access of a non-member ends with the friendship.
    public async Task RemoveAsync(Guid me, Guid friendUserId, CancellationToken ct = default)
    {
        if (me == friendUserId) return;
        var removed = await PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockPairAsync(db, me, friendUserId, c);
            var gone = await FriendDb.DeletePairAsync(db, me, friendUserId, c);
            await tx.CommitAsync(c);
            return gone.Count;
        }, ct, logger);
        if (removed > 0) await hints.PlanChangedAsync(null, OutingLive.Friends, [me, friendUserId]);
    }

    public async Task<CountedPageDto<BlockedPersonDto>> BlocksAsync(Guid me, (DateTime At, Guid Id)? cursor, int limit, CancellationToken ct = default)
    {
        var ps = new List<object> { FriendDb.Uuid("me", me), FriendDb.Int("take", limit + 1) };
        if (cursor is { } c)
        {
            ps.Add(FriendDb.At("at", c.At));
            ps.Add(FriendDb.Uuid("id", c.Id));
        }
        var rows = await db.Database.SqlQueryRaw<BlockRow>(WithCursor(BlocksSql, cursor is null ? null : BlockCursorFilter), ps.ToArray())
            .ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        return new CountedPageDto<BlockedPersonDto>
        {
            Items = page.Select(r => new BlockedPersonDto
            {
                UserId = r.UserId, Name = r.Name, Initial = MoneyPeople.Initial(r.Name), BlockedAt = Utc(r.BlockedAt),
                PhotoUrl = CloudinaryThumb.Apply(r.PhotoUrl, CloudinaryThumb.PersonFace),
            }).ToList(),
            Count = rows.Count > 0 ? rows[0].Total : 0,
            NextCursor = KeysetCursor.EncodeLast(page, rows.Count > limit, r => r.BlockedAt, r => r.BlockId),
        };
    }

    // null = person unknown, inactive or blocked-by-him (404 PersonNotFound). The username only between friends.
    public async Task<BlockContextDto?> BlockContextAsync(Guid me, Guid him, CancellationToken ct = default)
    {
        if (me == him) return null;
        var person = (await db.Database.SqlQueryRaw<ContextRow>(ContextPersonSql, FriendDb.Uuid("me", me), FriendDb.Uuid("him", him))
            .ToListAsync(ct)).FirstOrDefault();
        if (person is null) return null;
        var trips = await db.Database.SqlQueryRaw<TripRow>(TripsInCommonSql, FriendDb.Uuid("me", me), FriendDb.Uuid("him", him)).ToListAsync(ct);
        return new BlockContextDto
        {
            Person = new PersonDto
            {
                UserId = person.UserId, Name = person.Name, Username = person.Username, Initial = MoneyPeople.Initial(person.Name),
                PhotoUrl = CloudinaryThumb.Apply(person.PhotoUrl, CloudinaryThumb.PersonFace),
            },
            TripsInCommon = trips.Select(t => new TripInCommonDto { TripId = t.TripId, Title = t.Title, MyRole = t.MyRole }).ToList(),
        };
    }

    private static string WithCursor(string sql, string? filter) => sql.Replace("/*cursor*/", filter ?? string.Empty);

    private async Task<object[]> KeysetParamsAsync(Guid me, (DateTime At, Guid Id)? cursor, int limit)
    {
        var ps = new List<object> { FriendDb.Uuid("me", me), FriendDb.Int("take", limit + 1), await plusPlans.ParameterAsync() };
        if (cursor is { } c)
        {
            ps.Add(FriendDb.At("at", c.At));
            ps.Add(FriendDb.Uuid("id", c.Id));
        }
        return ps.ToArray();
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private sealed class ReceivedRow : IPersonColumns
    {
        public Guid RequestId { get; set; }
        public DateTime CreatedAt { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
    }

    private sealed class SentRow : IPersonColumns
    {
        public Guid RequestId { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime Now { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
    }

    private sealed class FriendRow : IPersonColumns
    {
        public string LowerName { get; set; } = string.Empty;
        public DateTime Since { get; set; }
        public string? Username { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
    }

    private sealed class BlockRow
    {
        public Guid UserId { get; set; }
        public Guid BlockId { get; set; }
        public DateTime BlockedAt { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int Total { get; set; }
    }

    private sealed class ContextRow
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Username { get; set; }
        public string? PhotoUrl { get; set; }
    }

    private sealed class TripRow
    {
        public Guid TripId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string MyRole { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; }
    }
}
