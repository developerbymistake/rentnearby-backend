using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;

namespace RentNearBy.Infrastructure.Services.Social;

// GET /social/profile-views?cursor. count = views of the last 30 IST days (sum of at most 30 day rows). A free caller gets the
// times ONLY (no id, name or photo leaves the server); a Plus caller gets the people. Blocks either way are left out at read,
// and so is a viewer who is paused or no longer a traveller (his profile would answer 404).
public sealed class ProfileViewReader(ApplicationDbContext db, ISeekerLimits seekerLimits, PlusPlans plusPlans)
{
    public const int PageSize = 30;

    internal static readonly string CountSql = $"""
        SELECT COALESCE(sum(d."Count"), 0)::int AS "Value" FROM "ProfileViewDays" d
        WHERE d."ViewedUserId" = @me AND d."Day" > @today - {OutingLimits.ProfileViewKeepDays}
        """;

    internal static readonly string PageSql = $"""
        SELECT v."CreatedAt" AS "ViewedAt", {FriendDb.PersonColumns("u", "p")}
        FROM "ProfileViews" v
        JOIN "Users" u ON u."Id" = v."ViewerUserId" AND {SocialSql.ActiveSeeker("u")}
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE v."ViewedUserId" = @me AND v."ViewDate" > @today - {OutingLimits.ProfileViewKeepDays}
          AND NOT EXISTS (SELECT 1 FROM "UserBlocks" ub
                          WHERE (ub."BlockerId" = @me AND ub."BlockedId" = v."ViewerUserId") OR (ub."BlockerId" = v."ViewerUserId" AND ub."BlockedId" = @me))
          /*cursor*/
        ORDER BY v."CreatedAt" DESC, v."ViewerUserId" DESC
        LIMIT @take
        """;

    private const string CursorFilter = """AND (v."CreatedAt", v."ViewerUserId") < (@at, @id)""";

    public async Task<ProfileViewsDto> ReadAsync(Guid me, (DateTime At, Guid Id)? cursor, CancellationToken ct = default)
    {
        var limits = await seekerLimits.GetAsync(me, ct);
        var today = IstTime.TodayIst(DateTime.UtcNow);
        var count = (await db.Database.SqlQueryRaw<int>(CountSql, FriendDb.Uuid("me", me),
            new Npgsql.NpgsqlParameter("today", NpgsqlTypes.NpgsqlDbType.Date) { Value = today }).ToListAsync(ct)).FirstOrDefault();
        var ps = new List<object>
        {
            FriendDb.Uuid("me", me), FriendDb.Int("take", PageSize + 1), await plusPlans.ParameterAsync(),
            new Npgsql.NpgsqlParameter("today", NpgsqlTypes.NpgsqlDbType.Date) { Value = today },
        };
        if (cursor is { } c)
        {
            ps.Add(FriendDb.At("at", c.At));
            ps.Add(FriendDb.Uuid("id", c.Id));
        }
        var rows = await db.Database.SqlQueryRaw<Row>(PageSql.Replace("/*cursor*/", cursor is null ? string.Empty : CursorFilter), ps.ToArray())
            .ToListAsync(ct);
        var page = rows.Take(PageSize).ToList();
        return new ProfileViewsDto
        {
            Count = count,
            Plus = limits.ProfileViews,
            Items = page.Select(r => new ProfileViewItemDto
            {
                ViewedAt = DateTime.SpecifyKind(r.ViewedAt, DateTimeKind.Utc),
                Person = limits.ProfileViews ? FriendDb.Person(r, today) : null,
            }).ToList(),
            // Free: the cursor is the time alone (an empty id sorts first, so the next page reads strictly older rows).
            NextCursor = KeysetCursor.EncodeLast(page, rows.Count > PageSize, r => r.ViewedAt, r => limits.ProfileViews ? r.UserId : Guid.Empty),
        };
    }

    private sealed class Row : IPersonColumns
    {
        public DateTime ViewedAt { get; set; }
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
}
