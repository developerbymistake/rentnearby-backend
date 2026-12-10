using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings.Join;

namespace RentNearBy.Infrastructure.Services.Buddy.Be4;

// N1, N2 and the counts of the old inbox routes. Trip title and actor name are read live; nothing stored is text. An outing's
// title is shown only while the caller may still see the outing (owner, member, or visible and not blocked); else null.
// GET /notices?tab=all|requests|plans is the traveller list (NoticeRowDto); without tab the owner roles' list stays as it was.
public sealed class NoticeReader(ApplicationDbContext db, IPaymentFeatureReader? payment = null, TimeProvider? clock = null)
{
    // The caller (@user) may still see the outing of alias a, by the rule of IOutingAccess: hidden still reads for its owner and
    // members, a tombstone for nobody; an invitee needs no block with the owner; anyone else needs a live public outing (or a
    // friends outing of a friend) and no block with the owner or a member.
    private static string Sees(string a) => $"""
        ({OutingSql.Visible(a)} AND ({OutingSql.IsOwner(a, "@user")} OR {OutingSql.IsJoined(a, "@user")}
          OR ({a}."HiddenByAdminAt" IS NULL AND {OutingSql.NotBlocked(a, "@user")}
              AND ({OutingSql.IsInvitee(a, "@user")}
                   OR ({OutingSql.NoBlockWithMembers(a, "@user")}
                       AND ({OutingSql.LivePublic(a)}
                            OR ({a}."Visibility" = '{OutingVisibilities.Friends}' AND {FriendSql.AreFriends($"{a}.\"OwnerUserId\"", "@user")})))))))
        """;

    // The actor of a notice is shown only without a block either way; his username only to a friend.
    private static readonly string ActorShown = $"""
        NOT EXISTS (SELECT 1 FROM "UserBlocks" ab WHERE (ab."BlockerId" = @user AND ab."BlockedId" = n."ActorUserId")
                                                     OR (ab."BlockerId" = n."ActorUserId" AND ab."BlockedId" = @user))
        """;

    // The place a FriendPosted row names: the spot of a spot outing, else its city.
    internal static string PlaceOf(string a) => $"""
        NULLIF(CASE WHEN starts_with({a}."PlaceRef", '{OutingFields.SpotRefPrefix}') THEN COALESCE(NULLIF({a}."PlaceName", ''), {a}."CityName")
                    ELSE {a}."CityName" END, '')
        """;

    // One statement: the page, then live trip title, actor name, expense title and traveller count joined to it (the count is
    // one grouped read over the page's PlanJoined outings).
    private static string PageSql(string keyset) => $"""
        WITH p AS (
          SELECT n.* FROM "UserNotices" n
          WHERE n."UserId" = @user AND n."Kind" = ANY(@kinds){keyset}
          ORDER BY n."UpdatedAt" DESC, n."Id" DESC
          LIMIT @take),
        j AS (
          SELECT m."TripId", count(*)::int AS "Joined" FROM "TripMembers" m
          WHERE m."Status" = '{TripMemberStatuses.Joined}'
            AND m."TripId" IN (SELECT p."TripId" FROM p WHERE p."Kind" = '{NoticeKinds.PlanJoined}')
          GROUP BY m."TripId")
        SELECT n."Id", n."Kind", n."TripId",
               CASE WHEN t."Id" IS NOT NULL THEN t."Title" WHEN jt."Id" IS NOT NULL THEN jt."Title" END AS "TripTitle",
               CASE WHEN n."Kind" IN ('{NoticeKinds.JoinRequest}', '{NoticeKinds.JoinAccepted}', '{NoticeKinds.JoinDeclined}', '{NoticeKinds.NearbyPosted}')
                    THEN NULLIF(COALESCE(jt."CityName", t."CityName"), '')
                    WHEN n."Kind" = '{NoticeKinds.FriendPosted}' THEN {PlaceOf("t")} END AS "TripCity",
               CASE WHEN {ActorShown} THEN n."ActorUserId" END AS "ActorUserId",
               CASE WHEN {ActorShown} THEN a."Name" END AS "ActorName",
               CASE WHEN {ActorShown} THEN a."ProfilePhotoUrl" END AS "ActorPhotoUrl",
               CASE WHEN {FriendSql.AreFriends("@user", "n.\"ActorUserId\"")} THEN a."Username" END AS "ActorUsername",
               CASE WHEN {ActorShown} THEN left(jr."Note", {SocialLimits.JoinNoticePreviewMax}) END AS "Preview",
               n."RefId", n."Amount",
               n."Count", n."CreatedAt", n."UpdatedAt", n."ReadAt",
               COALESCE(e."Title", f."Name",
                        CASE WHEN n."Kind" = '{NoticeKinds.StayEditApproved}' THEN s."Name"
                             WHEN n."Kind" = '{NoticeKinds.StayEditRejected}' THEN s."PendingEditRejectReason" END) AS "RefTitle",
               f."DateFrom" AS "RefDateFrom", f."DateTo" AS "RefDateTo", me."RoleId" AS "ViewerRoleId",
               CASE WHEN n."Kind" = '{NoticeKinds.PlanJoined}' AND t."Id" IS NOT NULL THEN 1 + COALESCE(j."Joined", 0) END AS "Travellers"
        FROM p n
        LEFT JOIN "Trips" t ON t."Id" = n."TripId" AND {Sees("t")}
        LEFT JOIN "Users" a ON a."Id" = n."ActorUserId"
        LEFT JOIN "TripJoinRequests" jr ON jr."Id" = n."TripId" AND n."Kind" = '{NoticeKinds.JoinRequest}'
        LEFT JOIN "Trips" jt ON jt."Id" = n."RefId" AND n."Kind" = '{NoticeKinds.JoinRequest}' AND {Sees("jt")}
        LEFT JOIN "Users" me ON me."Id" = @user
        LEFT JOIN "TripExpenses" e ON e."Id" = n."RefId" AND e."TripId" = n."TripId" AND e."DeletedAt" IS NULL
          AND n."Kind" IN ('{NoticeKinds.ExpenseAdded}', '{NoticeKinds.ShareChanged}')
          AND EXISTS (SELECT 1 FROM "Trips" et WHERE et."Id" = n."TripId" AND {OutingSql.Visible("et")}
                      AND ({OutingSql.IsOwner("et", "@user")} OR {OutingSql.IsJoined("et", "@user")}))
        LEFT JOIN "FestivalDates" f ON f."Id" = n."RefId" AND n."Kind" = '{NoticeKinds.FestivalReminder}'
        LEFT JOIN "StayListings" s ON s."Id" = n."RefId" AND n."Kind" IN ('{NoticeKinds.StayEditApproved}', '{NoticeKinds.StayEditRejected}')
        LEFT JOIN j ON j."TripId" = n."TripId"
        ORDER BY n."UpdatedAt" DESC, n."Id" DESC
        """;

    internal static readonly string FirstPageSql = PageSql(string.Empty);

    internal static readonly string NextPageSql = PageSql("""

            AND (n."UpdatedAt", n."Id") < (@at, @id)
        """.TrimEnd());

    internal const string UnreadSql = """
        SELECT count(*)::int AS "Value" FROM "UserNotices" WHERE "UserId" = @user AND "ReadAt" IS NULL AND "Kind" = ANY(@kinds)
        """;

    internal const string MarkReadSql = """
        UPDATE "UserNotices" SET "ReadAt" = now() WHERE "Id" = @id AND "UserId" = @user AND "ReadAt" IS NULL
        """;

    internal const string MarkAllReadSql = """
        UPDATE "UserNotices" SET "ReadAt" = now() WHERE "UserId" = @user AND "ReadAt" IS NULL AND "Kind" = ANY(@kinds)
        """;

    internal const string RemindedTodaySql = """
        SELECT "UserId" AS "Value" FROM "UserNotices"
        WHERE "TripId" = @trip AND "Kind" = 'SettleReminder' AND "UpdatedAt" >= @since
        """;

    // An account that is no longer a seeker sees only the owner kinds; the other rows stay and come back when he is a seeker again.
    internal static IReadOnlyList<string> KindsFor(bool seeker) => seeker ? NoticeKinds.All : NoticeKinds.Owner;

    // 2 statements: page, unread count.
    public async Task<NoticePageDto> PageAsync(Guid userId, bool seeker, (DateTime At, Guid Id)? after, int limit, CancellationToken ct = default)
    {
        var user = User(userId);
        var take = new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = limit + 1 };
        var rows = after is { } k
            ? await db.Database.SqlQueryRaw<Row>(NextPageSql, user, Kinds(seeker), take,
                new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(k.At, DateTimeKind.Utc) },
                new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = k.Id }).ToListAsync(ct)
            : await db.Database.SqlQueryRaw<Row>(FirstPageSql, user, Kinds(seeker), take).ToListAsync(ct);
        var hasMore = rows.Count > limit;
        var page = rows.Take(limit).Select(ToDto).ToList();
        var unread = await UnreadCountAsync(userId, seeker, ct);
        return new NoticePageDto
        {
            Items = page,
            NextCursor = KeysetCursor.EncodeLast(page, hasMore, i => i.UpdatedAt, i => i.Id),
            Unread = unread,
        };
    }

    public async Task<int> UnreadCountAsync(Guid userId, bool seeker, CancellationToken ct = default)
        => (await db.Database.SqlQueryRaw<int>(UnreadSql, User(userId), Kinds(seeker)).ToListAsync(ct)).FirstOrDefault();

    public Task MarkReadAsync(Guid id, Guid userId, CancellationToken ct = default)
        => db.Database.ExecuteSqlRawAsync(MarkReadSql, [new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id }, User(userId)], ct);

    public Task MarkAllReadAsync(Guid userId, bool seeker, CancellationToken ct = default)
        => db.Database.ExecuteSqlRawAsync(MarkAllReadSql, [User(userId), Kinds(seeker)], ct);

    // DELETE /notices: the kinds the caller's list shows. No tab = his whole list (a non-seeker: the owner kinds only, the
    // hidden traveller rows stay); a tab is a seeker's tab. null = unknown tab, or a tab asked by a non-seeker.
    public static IReadOnlyList<string>? ClearKinds(bool seeker, string? tab)
        => tab is null ? KindsFor(seeker) : seeker ? KindsOfTab(tab) : null;

    // ONE statement (ux_usernotices_user_kind_trip; unread only: ix_usernotices_user_unread), no row is loaded.
    public Task<int> ClearAsync(Guid userId, IReadOnlyList<string> kinds, bool unreadOnly, CancellationToken ct = default)
    {
        var list = kinds.ToArray();
        var rows = db.Set<UserNotice>().Where(n => n.UserId == userId && list.Contains(n.Kind));
        if (unreadOnly) rows = rows.Where(n => n.ReadAt == null);
        return rows.ExecuteDeleteAsync(ct);
    }

    // Payers of the trip whose SettleReminder was written since the given instant (start of the IST day).
    public async Task<IReadOnlySet<Guid>> RemindedSinceAsync(Guid tripId, DateTime sinceUtc, CancellationToken ct = default)
        => (await db.Database.SqlQueryRaw<Guid>(RemindedTodaySql,
                new NpgsqlParameter("trip", NpgsqlDbType.Uuid) { Value = tripId },
                new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(sinceUtc, DateTimeKind.Utc) })
            .ToListAsync(ct)).ToHashSet();

    public static NoticeItemDto ToDto(Row r)
    {
        var route = NoticeRoutes.For(r.Kind, r.TripId, r.RefId, ViewerKind(r.ViewerRoleId));
        // Both owner kinds need the festival dates to draw the row (the taxi route carries only its section).
        if (r.Kind == NoticeKinds.FestivalReminder && r.RefDateFrom is { } from && r.RefDateTo is { } to)
            route = route with { Args = new Dictionary<string, string>(route.Args) { ["dateFrom"] = from.ToString("yyyy-MM-dd"), ["dateTo"] = to.ToString("yyyy-MM-dd") } };
        var isJoin = r.Kind == NoticeKinds.JoinRequest;
        var isFriend = r.Kind is NoticeKinds.FriendRequest or NoticeKinds.FriendAccepted;
        return new NoticeItemDto
        {
            Id = r.Id,
            Kind = r.Kind,
            // JoinRequest: the slot is the request id and RefId the outing; friend kinds carry no outing.
            TripId = isJoin ? r.RefId : isFriend || r.TripId == NoticeKinds.NoTrip ? null : r.TripId,
            TripTitle = r.TripTitle,
            TripCity = r.TripCity,
            ActorUserId = r.ActorUserId,
            ActorName = r.ActorName,
            RefId = isJoin ? r.TripId : r.RefId,
            Amount = r.Kind == NoticeKinds.ExpenseRequests ? null : r.Amount,
            ActorPhotoUrl = CloudinaryThumb.Apply(r.ActorPhotoUrl, CloudinaryThumb.PersonFace),
            ActorUsername = r.ActorUsername,
            Preview = r.Preview,
            RefTitle = r.RefTitle,
            RefDateFrom = r.RefDateFrom,
            RefDateTo = r.RefDateTo,
            Travellers = r.Travellers,
            Count = r.Kind == NoticeKinds.ExpenseRequests ? r.Amount ?? r.Count : r.Count,
            CreatedAt = DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc),
            UpdatedAt = DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc),
            IsRead = r.ReadAt != null,
            Route = route.Route,
            Args = route.Args,
        };
    }

    // ------------------------------------------------------------------ GET /notices?tab= (traveller tabs, frames N1)

    public static IReadOnlyList<string>? KindsOfTab(string? tab) => tab switch
    {
        NoticeTabs.All => NoticeKinds.All.Where(k => !NoticeKinds.Owner.Contains(k) || k == NoticeKinds.PlanLimitsChanged).ToList(),
        NoticeTabs.Requests => NoticeKinds.Requests,
        NoticeTabs.Plans => [.. NoticeKinds.Plans, NoticeKinds.PlanLimitsChanged],
        _ => null,
    };

    // ONE statement: the page with the actor as a person and the outing title only while the caller still sees the outing.
    // Keyset over (UpdatedAt, Id) on ix_usernotices_user_updated.
    private static string TabPageSql(string keyset) => $"""
        WITH p AS (
          SELECT n.* FROM "UserNotices" n
          WHERE n."UserId" = @user AND n."Kind" = ANY(@kinds){keyset}
          ORDER BY n."UpdatedAt" DESC, n."Id" DESC
          LIMIT @take)
        SELECT n."Id", n."Kind", n."UpdatedAt", n."ReadAt", n."TripId" AS "Slot", n."RefId",
               CASE WHEN n."Kind" = '{NoticeKinds.FriendReqWaiting}' THEN
                      (SELECT count(*)::int FROM {FriendSql.FriendRequests} fr
                       JOIN "Users" fs ON fs."Id" = fr."FromUserId" AND {RentNearBy.Infrastructure.Services.Social.SocialSql.ActiveSeeker("fs")}
                       WHERE fr."ToUserId" = @user AND fr."Status" = '{FriendRequestStatuses.Pending}' AND fr."ExpiresAt" > now()
                         AND NOT {RentNearBy.Infrastructure.Services.Social.SocialSql.BlockedEitherWay("@user", "fr.\"FromUserId\"")})
                    ELSE n."Amount" END AS "Amount",
               t."Title" AS "TripTitle",
               CASE WHEN n."Kind" = '{NoticeKinds.FriendPosted}' THEN {PlaceOf("t")} END AS "PlaceName",
               CASE WHEN n."Kind" = '{NoticeKinds.PlanLimitsChanged}' THEN
                      (SELECT CASE WHEN bool_and(l."Kind" = '{OutingKinds.Event}') THEN '{OutingKinds.Event}'
                                 WHEN bool_and(l."Kind" = '{OutingKinds.Ride}') THEN '{OutingKinds.Ride}' ELSE '{OutingKinds.Plan}' END
                       FROM "Trips" l WHERE l."OwnerUserId" = @user AND l."LockedAt" IS NOT NULL AND l."State" <> '{OutingStates.Deleted}')
                    ELSE k."Kind" END AS "TripKind",
               (n."ActorUserId" IS NOT NULL AND a."Id" IS NOT NULL AND NOT EXISTS (
                  SELECT 1 FROM "UserBlocks" b WHERE (b."BlockerId" = @user AND b."BlockedId" = n."ActorUserId")
                                                OR (b."BlockerId" = n."ActorUserId" AND b."BlockedId" = @user))) AS "HasActor",
               {OutingPeople.Columns("a", "ap")}
        FROM p n
        LEFT JOIN "Trips" t ON t."Id" = (CASE WHEN n."Kind" = '{NoticeKinds.JoinRequest}' THEN n."RefId" ELSE n."TripId" END) AND {Sees("t")}
        LEFT JOIN "Trips" k ON k."Id" = n."TripId" AND n."Kind" IN ('{NoticeKinds.PlanDeleted}', '{NoticeKinds.PlanHidden}', '{NoticeKinds.FriendPosted}')
        LEFT JOIN "Users" a ON a."Id" = n."ActorUserId"
        LEFT JOIN "UserProfiles" ap ON ap."UserId" = a."Id"
        ORDER BY n."UpdatedAt" DESC, n."Id" DESC
        """;

    internal static readonly string TabFirstPageSql = TabPageSql(string.Empty);

    internal static readonly string TabNextPageSql = TabPageSql(""" AND (n."UpdatedAt", n."Id") < (@at, @id)""");

    public async Task<PageDto<NoticeRowDto>> TabPageAsync(Guid userId, string tab, (DateTime At, Guid Id, int Depth)? cursor, int limit,
        CancellationToken ct = default)
    {
        var kinds = KindsOfTab(tab) ?? throw new ArgumentException("Unknown notice tab.", nameof(tab));
        var ps = new List<object>
        {
            User(userId),
            new NpgsqlParameter("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = kinds.ToArray() },
            new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = limit + 1 },
        };
        if (cursor is { } c)
        {
            ps.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(c.At, DateTimeKind.Utc) });
            ps.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = c.Id });
        }
        var rows = await db.Database.SqlQueryRaw<TabRow>(cursor is null ? TabFirstPageSql : TabNextPageSql, ps.ToArray()).ToListAsync(ct);
        var paymentOn = payment is not null && (await payment.GetAsync()).Enabled;
        var today = IstTime.TodayIst((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        var page = rows.Take(limit).ToList();
        var last = page.LastOrDefault();
        return new PageDto<NoticeRowDto>
        {
            Items = page.Select(r => ToRow(r, today, paymentOn)).ToList(),
            NextCursor = rows.Count > limit && last is not null ? KeysetCursor.Sign(last.UpdatedAt, last.Id, (cursor?.Depth ?? 1) + 1) : null,
        };
    }

    internal static NoticeRowDto ToRow(TabRow r, DateOnly todayIst, bool paymentOn) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        Actor = r.HasActor ? OutingPeople.Lite(r, todayIst, paymentOn) : null,
        TripId = r.Kind == NoticeKinds.JoinRequest ? r.RefId
            : (NoticeKinds.Outing.Contains(r.Kind) || r.Kind == NoticeKinds.ExpenseRequests) && r.Slot != NoticeKinds.NoTrip ? r.Slot : null,
        TripTitle = r.TripTitle,
        TripKind = r.TripKind is { } kind ? OutingKinds.ToWire(kind) : null,
        PlaceName = r.PlaceName,
        CreatedAt = DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc),
        Read = r.ReadAt != null,
        Count = r.Kind is NoticeKinds.ProfileViewsDaily or NoticeKinds.FriendReqWaiting or NoticeKinds.ExpenseRequests ? r.Amount : null,
    };

    internal sealed class TabRow : OutingPersonCols
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; }
        public DateTime? ReadAt { get; set; }
        public Guid Slot { get; set; }
        public Guid? RefId { get; set; }
        public int? Amount { get; set; }
        public string? TripTitle { get; set; }
        public string? TripKind { get; set; }
        public string? PlaceName { get; set; }
        public bool HasActor { get; set; }
    }

    private static NpgsqlParameter User(Guid userId) => new("user", NpgsqlDbType.Uuid) { Value = userId };

    private static NpgsqlParameter Kinds(bool seeker) => new("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = KindsFor(seeker).ToArray() };

    // The owner kinds route by the viewer's listing kind; a Seeker or an unknown role routes as a stay (never throws).
    public static string? ViewerKind(Guid? roleId)
        => roleId == UserRoles.TaxiDriverId ? ListingKinds.Taxi : roleId == UserRoles.StayOwnerId ? ListingKinds.Stay : null;

    public sealed class Row
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public Guid TripId { get; set; }
        public string? TripTitle { get; set; }
        public string? TripCity { get; set; }
        public Guid? ActorUserId { get; set; }
        public string? ActorName { get; set; }
        public string? ActorPhotoUrl { get; set; }
        public string? ActorUsername { get; set; }
        public string? Preview { get; set; }
        public Guid? RefId { get; set; }
        public int? Amount { get; set; }
        public int Count { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? ReadAt { get; set; }
        public string? RefTitle { get; set; }
        public DateOnly? RefDateFrom { get; set; }
        public DateOnly? RefDateTo { get; set; }
        public Guid? ViewerRoleId { get; set; }
        public int? Travellers { get; set; }
    }
}
