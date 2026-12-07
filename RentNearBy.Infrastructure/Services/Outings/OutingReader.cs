using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;
using Microsoft.Extensions.Logging.Abstractions;
using static RentNearBy.Infrastructure.Services.Outings.OutingParams;

namespace RentNearBy.Infrastructure.Services.Outings;

// Card columns of a Trips row t with its owner o / op. The facts the list needs come with them.
public class OutingCardRow
{
    public Guid? OwnerUserId { get; set; }
    public string Visibility { get; set; } = OutingVisibilities.InviteOnly;
    public string State { get; set; } = OutingStates.Active;
    public bool Hidden { get; set; }
    public bool Locked { get; set; }
    public bool IsOwner { get; set; }
    public bool FriendOfOwner { get; set; }

    public Guid TripId { get; set; }
    public string Kind { get; set; } = OutingKinds.Plan;
    public string JoinGender { get; set; } = JoinGenders.Anyone;
    public string Title { get; set; } = string.Empty;
    public string About { get; set; } = string.Empty;
    public long CityKey { get; set; }
    public string CityName { get; set; } = string.Empty;
    public string? StateName { get; set; }
    public double CityLatitude { get; set; }
    public double CityLongitude { get; set; }
    public string? DateMode { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public short? WindowMonths { get; set; }
    public DateOnly? WindowUntil { get; set; }
    public DateTime? EventAt { get; set; }
    public string? PlaceName { get; set; }
    public string? PlaceRef { get; set; }
    // The photo of the spot of a plan made on one (its TripPlaces row).
    public string? SpotImage { get; set; }
    public string? PlaceDetail { get; set; }
    public double? PlaceLatitude { get; set; }
    public double? PlaceLongitude { get; set; }
    // Rides only: the meeting point.
    public string? MeetName { get; set; }
    public string? MeetDetail { get; set; }
    public string? MeetLandmark { get; set; }
    public double? MeetLatitude { get; set; }
    public double? MeetLongitude { get; set; }
    public short Seats { get; set; }
    public short MemberCount { get; set; }
    public short? Adults { get; set; }
    public short? Children { get; set; }
    public int EditVersion { get; set; }
    public int PlacesVersion { get; set; }
    public DateTime? LockedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SortAt { get; set; }

    public string OwnerName { get; set; } = string.Empty;
    public string? OwnerUsername { get; set; }
    public string? OwnerPhoto { get; set; }
    public int OwnerTrips { get; set; }
    public string? OwnerHomeCity { get; set; }
    public short? OwnerBirthYear { get; set; }
    public short? OwnerBirthMonth { get; set; }
    public DateOnly? OwnerLastActive { get; set; }
    public bool OwnerPlus { get; set; }
}

// A row of the "mine" tab: the card + how many join requests wait for the owner.
public sealed class OutingMineRow : OutingCardRow
{
    public int Waiting { get; set; }
}

// The page row: the access facts + the card + what the viewer block and the member block need.
public sealed class OutingPageRow : OutingCardRow
{
    public bool LivePublic { get; set; }
    public bool IsJoined { get; set; }
    public bool IsInvitee { get; set; }
    public bool NotBlocked { get; set; }
    public bool NoBlockWithMembers { get; set; }
    public bool OwnerActive { get; set; }

    public string? ViewerGender { get; set; }
    public bool ViewerUnderReview { get; set; }
    public Guid? InviteMemberId { get; set; }
    public bool Banned { get; set; }
    public Guid? MyRequestId { get; set; }
    public DateTime? MyDeclinedAt { get; set; }
    public bool RequestsFull { get; set; }
    public int? Waiting { get; set; }
    public Guid? ChatRoomId { get; set; }
    public int PlacesCount { get; set; }
    // TripExpenseState.ExpenseCount, the same fact ITripMoneyCards reads.
    public int ExpenseCount { get; set; }
    // The owner holds a live stay or taxi enquiry, an active taxi request or a booking (read for the owner only).
    public bool OwnerHasAny { get; set; }
    // The owner's taxi request is running (read for the owner only).
    public bool TaxiRequestActive { get; set; }
    public string[] Faces { get; set; } = [];

    public OutingAccessFacts Facts() => new()
    {
        OwnerUserId = OwnerUserId, Visibility = Visibility, State = State, Hidden = Hidden, Locked = Locked, LivePublic = LivePublic,
        IsOwner = IsOwner, IsJoined = IsJoined, IsInvitee = IsInvitee, FriendOfOwner = FriendOfOwner, NotBlocked = NotBlocked,
        NoBlockWithMembers = NoBlockWithMembers, OwnerActive = OwnerActive,
    };
}

// Reads of one outing and of the caller's lists (mine, joined, past, locked). One statement per read; keyset paging only.
// Mine and ById are re-homed from the old public post reader (RR-1) onto the outing row.
public sealed class OutingReader(
    ApplicationDbContext db, ISeekerLimits seekerLimits, IConfiguration configuration, TimeProvider clock,
    ITripLedger? ledger = null, ITripAccess? tripAccess = null)
{
    private const char FaceSep = '\u001f';

    private static readonly string OwnerPlusSql =
        $"""(COALESCE(op."ShowPlusBadge", false) AND EXISTS (SELECT 1 FROM "UserPlans" upl WHERE upl."UserId" = t."OwnerUserId" AND upl."FeatureKey" = '{PlanFeatures.Seeker}' AND {PlanRowSql.EntitledSql("upl")}))""";

    private static readonly string CardColumns = $"""
        t."Id" AS "TripId", t."Kind", t."JoinGender", t."Title", t."About", t."CityKey", t."CityName", t."StateName",
        t."CityLatitude", t."CityLongitude", t."DateMode", t."StartDate", t."EndDate", t."WindowMonths", t."WindowUntil", t."EventAt",
        t."PlaceName", t."PlaceRef",
        (SELECT sp."ImageUrl" FROM "TripPlaces" sp WHERE sp."TripId" = t."Id" AND t."PlaceRef" = '{OutingFields.SpotRefPrefix}' || sp."SpotId"
           LIMIT 1) AS "SpotImage",
        t."PlaceDetail", t."PlaceLatitude", t."PlaceLongitude",
        t."MeetName", t."MeetDetail", t."MeetLandmark", t."MeetLatitude", t."MeetLongitude", t."Seats", t."MemberCount", t."Adults", t."Children",
        t."EditVersion", t."PlacesVersion", t."LockedAt", t."CompletedAt", t."CreatedAt",
        COALESCE(o."Name", '') AS "OwnerName", o."Username" AS "OwnerUsername", o."ProfilePhotoUrl" AS "OwnerPhoto",
        COALESCE(o."CompletedTripsCount", 0) AS "OwnerTrips", op."HomeCityName" AS "OwnerHomeCity",
        op."BirthYear" AS "OwnerBirthYear", op."BirthMonth" AS "OwnerBirthMonth", op."LastActiveDate" AS "OwnerLastActive",
        {OwnerPlusSql} AS "OwnerPlus"
        """;

    private static readonly string ListFacts = $"""
        t."OwnerUserId", t."Visibility", t."State",
        (t."HiddenByAdminAt" IS NOT NULL) AS "Hidden", (t."LockedAt" IS NOT NULL) AS "Locked",
        COALESCE({OutingSql.IsOwner("t", "@me")}, false) AS "IsOwner",
        {FriendSql.AreFriends("t.\"OwnerUserId\"", "@me")} AS "FriendOfOwner"
        """;

    private const string OwnerJoins = """
        LEFT JOIN "Users" o ON o."Id" = t."OwnerUserId"
        LEFT JOIN "UserProfiles" op ON op."UserId" = t."OwnerUserId"
        """;

    private const string NotBlockedWithMe = """
        NOT EXISTS (SELECT 1 FROM "UserBlocks" xb WHERE (xb."BlockerId" = @me AND xb."BlockedId" = {0}) OR (xb."BlockerId" = {0} AND xb."BlockedId" = @me))
        """;

    // The statuses are the ones TripArrangeRules counts as asked, offered or booked.
    private static readonly string OwnerHasAnySql = $"""
        (COALESCE(t."OwnerUserId" = @me, false) AND (
          EXISTS (SELECT 1 FROM "TripEnquiries" oe WHERE oe."TripId" = t."Id" AND oe."TravellerUserId" = t."OwnerUserId"
                    AND oe."Status" IN {TripEnquiryStatuses.OpenSqlList})
          OR EXISTS (SELECT 1 FROM "TaxiRequests" oq WHERE oq."TravellerUserId" = t."OwnerUserId" AND oq."TripId" = t."Id"
                    AND oq."Status" IN ({RequestStates.ActiveSqlList}))
          OR EXISTS (SELECT 1 FROM "TaxiBookings" ob WHERE ob."TravellerUserId" = t."OwnerUserId" AND ob."TripId" = t."Id"
                    AND ob."Status" <> '{BookingStates.Cancelled}')))
        """;

    private static readonly string TaxiRequestActiveSql = $"""
        (COALESCE(t."OwnerUserId" = @me, false) AND EXISTS (SELECT 1 FROM "TaxiRequests" aq
           WHERE aq."TravellerUserId" = t."OwnerUserId" AND aq."TripId" = t."Id" AND aq."Status" IN ({RequestStates.ActiveSqlList})))
        """;

    // The waiting requests the owner can act on (active requester, no block either way).
    private static readonly string WaitingCountSql = $"""
        (SELECT count(*)::int FROM "TripJoinRequests" r JOIN "Users" wu ON wu."Id" = r."RequesterId" AND wu."IsActive"
          WHERE r."TripId" = t."Id" AND r."Status" = '{JoinRequestStatuses.Waiting}'
            AND {string.Format(NotBlockedWithMe, "r.\"RequesterId\"")})
        """;

    private static readonly string PageSql = $"""
        SELECT {OutingAccessGate.FactsColumns}, {CardColumns}, NULL::timestamptz AS "SortAt",
          vp."Gender" AS "ViewerGender", (vp."GenderReviewAt" IS NOT NULL) AS "ViewerUnderReview",
          (SELECT m."Id" FROM "TripMembers" m WHERE m."TripId" = t."Id" AND m."UserId" = @me
             AND m."Status" = '{TripMemberStatuses.Invited}' AND m."InviteExpiresAt" > now() LIMIT 1) AS "InviteMemberId",
          EXISTS (SELECT 1 FROM "TripMembers" m WHERE m."TripId" = t."Id" AND m."UserId" = @me
             AND m."Status" = '{TripMemberStatuses.Removed}') AS "Banned",
          (SELECT r."Id" FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."RequesterId" = @me
             AND r."Status" = '{JoinRequestStatuses.Waiting}' LIMIT 1) AS "MyRequestId",
          (SELECT max(r."DecidedAt") FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."RequesterId" = @me
             AND r."Status" = '{JoinRequestStatuses.Declined}') AS "MyDeclinedAt",
          ((SELECT count(*) FROM "TripJoinRequests" r WHERE r."TripId" = t."Id"
             AND r."Status" = '{JoinRequestStatuses.Waiting}') >= {OutingLimits.PendingRequestsMax}) AS "RequestsFull",
          CASE WHEN t."OwnerUserId" = @me THEN {WaitingCountSql} END AS "Waiting",
          (SELECT c."Id" FROM "ChatRooms" c WHERE c."TripId" = t."Id" AND c."Kind" = '{ChatKinds.Trip}' LIMIT 1) AS "ChatRoomId",
          (SELECT count(*)::int FROM "TripPlaces" p WHERE p."TripId" = t."Id") AS "PlacesCount",
          COALESCE((SELECT st."ExpenseCount" FROM "TripExpenseState" st WHERE st."TripId" = t."Id"), 0) AS "ExpenseCount",
          {OwnerHasAnySql} AS "OwnerHasAny",
          {TaxiRequestActiveSql} AS "TaxiRequestActive",
          ARRAY(SELECT COALESCE(gu."Name", '') || chr(31) || COALESCE(gu."ProfilePhotoUrl", '')
                FROM "TripMembers" gm JOIN "Users" gu ON gu."Id" = gm."UserId"
                WHERE gm."TripId" = t."Id" AND gm."Status" = '{TripMemberStatuses.Joined}'
                  AND {string.Format(NotBlockedWithMe, "gm.\"UserId\"")}
                ORDER BY gm."JoinedAt", gm."UserId" LIMIT {OutingLimits.GoingPreviewMax - 1}) AS "Faces"
        FROM "Trips" t
        {OwnerJoins}
        LEFT JOIN "UserProfiles" vp ON vp."UserId" = @me
        WHERE t."Id" = @trip
        """;

    private const string MineAfter = """AND (t."CreatedAt", t."Id") < (@at, @id)""";
    private const string JoinedAfter = """AND (m."JoinedAt", m."TripId") < (@at, @id)""";
    private const string PastAfter = """AND (t."CompletedAt", t."Id") < (@at, @id)""";
    private const string RequestedAfter = """AND (r."CreatedAt", r."TripId") < (@at, @id)""";

    private static string MineSql(bool next) => $"""
        SELECT {ListFacts}, {CardColumns}, t."CreatedAt" AS "SortAt", {WaitingCountSql} AS "Waiting"
        FROM "Trips" t
        {OwnerJoins}
        WHERE t."OwnerUserId" = @me AND t."State" = '{OutingStates.Active}' AND (@kind = '' OR t."Kind" = @kind)
          {(next ? MineAfter : string.Empty)}
        ORDER BY t."CreatedAt" DESC, t."Id" DESC
        LIMIT @take
        """;

    private static string JoinedSql(bool next) => $"""
        SELECT {ListFacts}, {CardColumns}, m."JoinedAt" AS "SortAt"
        FROM "TripMembers" m
        JOIN "Trips" t ON t."Id" = m."TripId"
        {OwnerJoins}
        WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Joined}' AND t."State" = '{OutingStates.Active}'
          AND (@kind = '' OR t."Kind" = @kind)
          {(next ? JoinedAfter : string.Empty)}
        ORDER BY m."JoinedAt" DESC, m."TripId" DESC
        LIMIT @take
        """;

    // The caller's Waiting join requests (ix_tripjoinrequests_requester_waiting), newest request first; only outings
    // whose page the caller may still open (OutingAccessGate.VisitorSeesSql).
    private static string RequestedSql(bool next) => $"""
        SELECT {ListFacts}, {CardColumns}, r."CreatedAt" AS "SortAt"
        FROM "TripJoinRequests" r
        JOIN "Trips" t ON t."Id" = r."TripId"
        {OwnerJoins}
        WHERE r."RequesterId" = @me AND r."Status" = '{JoinRequestStatuses.Waiting}' AND t."State" = '{OutingStates.Active}'
          AND (@kind = '' OR t."Kind" = @kind)
          AND {OutingAccessGate.VisitorSeesSql}
          {(next ? RequestedAfter : string.Empty)}
        ORDER BY r."CreatedAt" DESC, r."TripId" DESC
        LIMIT @take
        """;

    // Owned and joined completed outings: two bounded index scans merged by CompletedAt.
    private static string PastSql(bool next)
    {
        var after = next ? PastAfter : string.Empty;
        return $"""
            WITH ids AS (
              (SELECT t."Id", t."CompletedAt" FROM "Trips" t
               WHERE t."OwnerUserId" = @me AND t."State" = '{OutingStates.Completed}' AND (@kind = '' OR t."Kind" = @kind) {after}
               ORDER BY t."CompletedAt" DESC, t."Id" DESC LIMIT @take)
              UNION ALL
              (SELECT t."Id", t."CompletedAt" FROM "TripMembers" m JOIN "Trips" t ON t."Id" = m."TripId"
               WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Joined}' AND t."State" = '{OutingStates.Completed}'
                 AND (@kind = '' OR t."Kind" = @kind) {after}
               ORDER BY t."CompletedAt" DESC, t."Id" DESC LIMIT @take))
            SELECT {ListFacts}, {CardColumns}, t."CompletedAt" AS "SortAt"
            FROM ids JOIN "Trips" t ON t."Id" = ids."Id"
            {OwnerJoins}
            ORDER BY t."CompletedAt" DESC, t."Id" DESC
            LIMIT @take
            """;
    }

    private static readonly string MineFirstSql = MineSql(false), MineNextSql = MineSql(true);
    private static readonly string JoinedFirstSql = JoinedSql(false), JoinedNextSql = JoinedSql(true);
    private static readonly string PastFirstSql = PastSql(false), PastNextSql = PastSql(true);
    internal static readonly string RequestedFirstSql = RequestedSql(false), RequestedNextSql = RequestedSql(true);

    private static readonly string LockedSql = $"""
        SELECT {ListFacts}, {CardColumns}, t."LockedAt" AS "SortAt"
        FROM "Trips" t
        {OwnerJoins}
        WHERE t."OwnerUserId" = @me AND t."LockedAt" IS NOT NULL AND t."State" = '{OutingStates.Active}'
        ORDER BY t."LockedAt" DESC, t."Id" DESC
        LIMIT {OutingLimits.LockedListMax}
        """;

    // Cards of given ids as the caller may see them (invites, link preview). No access check here: the caller filtered.
    private static readonly string CardsByIdSql = $"""
        SELECT {ListFacts}, {CardColumns}, t."CreatedAt" AS "SortAt"
        FROM "Trips" t
        {OwnerJoins}
        WHERE t."Id" = ANY(@ids)
        """;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private string ShareBase => TripInvites.PublicBaseUrl(configuration[TripInvites.ConfigKey]);

    // null = not visible to the caller (404 TripNotFound, one shape for every reason).
    public async Task<OutingPageDto?> PageAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<OutingPageRow>(PageSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct);
        if (rows.Count == 0) return null;
        var row = rows[0];
        var access = OutingAccessGate.Decide(row.Facts());
        if (!access.CanSee) return null;
        var lockReason = await LockReasonAsync(me, access.Role == OutingRole.Owner && row.Locked, ct);
        var page = ToPage(row, access, Now, ShareBase, lockReason);
        if (page.Member is { } member)
            member.Money = await MoneyAsync(me, row, access.Role == OutingRole.Owner, ct);
        return page;
    }

    // The money block of a plan that has ended (completed, or past its end date). The ledger is read only when it has expenses.
    private async Task<TripMoneyStateDto?> MoneyAsync(Guid me, OutingPageRow row, bool owner, CancellationToken ct)
    {
        var today = IstTime.TodayIst(Now);
        if (!OutingKinds.HasDestination(row.Kind)) return null;
        if (row.State != OutingStates.Completed && !TripExpenseRules.TripEnded(row.EndDate, today)) return null;
        var frozen = TripExpenseRules.Frozen(row.EndDate, row.CompletedAt, today);
        var canAdd = owner && !frozen;
        var names = new Dictionary<Guid, string>();
        var standing = new MoneyStanding(MoneyStates.None, 0, []);
        if (row.ExpenseCount > 0)
        {
            // The same order as the settle up screen, so the amounts agree.
            var travellers = await (tripAccess ?? new Buddy.TripAccess(db)).GetTravellersAsync(row.TripId, includeFormer: true, ct);
            var reader = ledger ?? new Buddy.TripLedger(db, NullLogger<Buddy.TripLedger>.Instance);
            var snapshot = await reader.LoadAsync(row.TripId, MoneyPeople.CanonicalOrder(travellers, []), ct);
            standing = MoneyStateRules.Of(snapshot, me);
            foreach (var t in travellers) names.TryAdd(t.UserId, t.Name);
        }
        return MoneyStateRules.Dto(standing, names, frozen, canAdd);
    }

    // tab: mine | joined | past | requested. Bad cursor = null (the handler answers 400).
    public async Task<PageDto<OutingCardDto>?> MineAsync(Guid me, string tab, string? kind, string? cursor, int limit, CancellationToken ct = default)
    {
        var next = !string.IsNullOrEmpty(cursor);
        DateTime at = default;
        Guid id = default;
        var depth = 0;
        if (next && !KeysetCursor.TryRead(cursor, out at, out id, out depth)) return null;
        var sql = tab switch
        {
            OutingMineTabs.Joined => next ? JoinedNextSql : JoinedFirstSql,
            OutingMineTabs.Past => next ? PastNextSql : PastFirstSql,
            OutingMineTabs.Requested => next ? RequestedNextSql : RequestedFirstSql,
            _ => next ? MineNextSql : MineFirstSql,
        };
        var ps = new List<Npgsql.NpgsqlParameter>
        {
            Uuid("me", me), Int("take", limit + 1), Text("kind", OutingKinds.FromWire(kind) ?? string.Empty),
        };
        if (next)
        {
            ps.Add(At("at", at));
            ps.Add(Uuid("id", id));
        }
        // Only the "mine" statements carry the waiting count.
        var rows = sql == MineFirstSql || sql == MineNextSql
            ? (await db.Database.SqlQueryRaw<OutingMineRow>(sql, ps.ToArray()).ToListAsync(ct)).ToList<OutingCardRow>()
            : await db.Database.SqlQueryRaw<OutingCardRow>(sql, ps.ToArray()).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var now = Now;
        var last = page.Count > 0 ? page[^1] : null;
        var lockReason = await LockReasonAsync(me, page.Any(r => r.Locked && MyStateOfList(r, tab) == OutingMyStates.Owner), ct);
        return new PageDto<OutingCardDto>
        {
            Items = page.Select(r => ToCard(r, MyStateOfList(r, tab), now, lockReason)).ToList(),
            NextCursor = rows.Count > limit && last?.SortAt is { } sortAt ? KeysetCursor.Sign(Utc(sortAt), last.TripId, depth + 1) : null,
        };
    }

    public async Task<LockedItemsDto> LockedAsync(Guid me, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<OutingCardRow>(LockedSql, Uuid("me", me)).ToListAsync(ct);
        var limits = await seekerLimits.GetAsync(me, ct);
        var lockReason = OutingLockRules.ReasonOf(limits.PlanState);
        return new LockedItemsDto
        {
            Items = rows.Select(r => new LockedItemDto
            {
                TripId = r.TripId,
                Kind = OutingKinds.ToWire(r.Kind),
                Title = r.Title,
                When = When(r),
                GoingCount = OutingFields.GoingCount(r.MemberCount),
                LockedAt = Utc(r.LockedAt ?? r.CreatedAt),
                LockReason = lockReason,
            }).ToList(),
            FreePlans = limits.FreePlans,
            FreeEvents = limits.FreeEvents,
            FreeRides = limits.FreeRides,
        };
    }

    // Cards for rows the caller already may see (invite list, link preview). myState from the facts.
    public async Task<IReadOnlyDictionary<Guid, OutingCardDto>> CardsAsync(Guid me, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        if (tripIds.Count == 0) return new Dictionary<Guid, OutingCardDto>();
        var rows = await db.Database.SqlQueryRaw<OutingCardRow>(CardsByIdSql, Uuid("me", me), Uuids("ids", tripIds)).ToListAsync(ct);
        var now = Now;
        var lockReason = await LockReasonAsync(me, rows.Any(r => r.IsOwner && r.Locked), ct);
        return rows.ToDictionary(r => r.TripId, r => ToCard(r, r.IsOwner ? OutingMyStates.Owner : OutingMyStates.None, now, lockReason));
    }

    private static string MyStateOfList(OutingCardRow r, string tab) => tab switch
    {
        OutingMineTabs.Requested => OutingMyStates.Requested,
        _ => tab == OutingMineTabs.Mine || r.IsOwner ? OutingMyStates.Owner : OutingMyStates.Member,
    };

    // The owner's lock reason (OutingLockRules.ReasonOf, the rule of /trips/locked), read only when an answer shows a locked own row.
    private async Task<string?> LockReasonAsync(Guid me, bool needed, CancellationToken ct)
        => needed ? OutingLockRules.ReasonOf((await seekerLimits.GetAsync(me, ct)).PlanState) : null;

    // ------------------------------------------------------------------------------------------------------------ mapping

    public static OutingWhenDto When(OutingCardRow r)
    {
        if (OutingKinds.IsTimed(r.Kind)) return new OutingWhenDto { Mode = OutingDateModes.WireAt, EventAt = Utc(r.EventAt) };
        if (r.DateMode == OutingDateModes.Rough)
            return new OutingWhenDto { Mode = OutingDateModes.WireRough, Months = r.WindowMonths, WindowUntil = r.WindowUntil };
        return new OutingWhenDto { Mode = OutingDateModes.WireExact, StartDate = r.StartDate, EndDate = r.EndDate };
    }

    public static PersonLiteDto Owner(OutingCardRow r, DateOnly todayIst) => new()
    {
        UserId = r.OwnerUserId ?? Guid.Empty,
        Name = r.OwnerName,
        PhotoUrl = CloudinaryThumb.Apply(r.OwnerPhoto, CloudinaryThumb.PersonFace),
        Initial = Initial(r.OwnerName),
        Age = r.OwnerBirthYear is { } y && r.OwnerBirthMonth is { } m && y > 0 ? OutingClock.Age(y, m, todayIst) : null,
        HomeCity = r.OwnerHomeCity,
        Level = TravelLevels.Level(r.OwnerTrips),
        Plus = r.OwnerPlus,
        ActiveLine = OutingClock.ActiveLine(r.OwnerLastActive, todayIst),
        Username = (r.FriendOfOwner || r.IsOwner) ? r.OwnerUsername : null,
    };

    public static string Initial(string? name)
    {
        var t = name?.Trim();
        return string.IsNullOrEmpty(t) ? "?" : char.ToUpperInvariant(t[0]).ToString();
    }

    // myState decides the privacy shape: locked / lockReason only for the owner, readOnly for everyone else.
    public static OutingCardDto ToCard(OutingCardRow r, string myState, DateTime nowUtc, string? ownerLockReason)
    {
        var card = new OutingCardDto();
        Fill(card, r, myState, nowUtc, ownerLockReason);
        return card;
    }

    private static void Fill(OutingCardDto card, OutingCardRow r, string myState, DateTime nowUtc, string? ownerLockReason)
    {
        var today = IstTime.TodayIst(nowUtc);
        card.TripId = r.TripId;
        card.Kind = OutingKinds.ToWire(r.Kind);
        card.Title = r.Title;
        card.City = new CityRefDto { Key = r.CityKey, Name = r.CityName, State = r.StateName };
        card.When = When(r);
        card.PlaceName = r.Kind == OutingKinds.Event ? r.PlaceName : null;
        card.MeetName = r.Kind == OutingKinds.Ride ? r.MeetName : null;
        card.Spot = OutingFeedReader.SpotOf(r.Kind, r.PlaceRef, r.PlaceName);
        card.CoverUrl = card.Spot is null ? null : OutingFeedReader.Cover(r.SpotImage);
        card.WaitingRequests = (r as OutingMineRow)?.Waiting;
        card.Seats = r.Seats;
        card.SeatsLeft = OutingFields.SeatsLeft(r.Seats, r.MemberCount);
        card.GoingCount = OutingFields.GoingCount(r.MemberCount);
        card.JoinGender = r.JoinGender;
        card.Visibility = OutingVisibilities.ToWire(r.Visibility);
        card.Owner = Owner(r, today);
        card.MyState = myState;
        card.Status = OutingWireStatuses.Of(r.State, r.Kind, r.DateMode, r.StartDate, r.EndDate, today);
        card.CreatedAt = Utc(r.CreatedAt);
        if (myState == OutingMyStates.Owner)
        {
            card.Locked = r.Locked;
            card.LockReason = r.Locked ? ownerLockReason : null;
            card.ReadOnly = null;
        }
        else
        {
            card.Locked = null;
            card.LockReason = null;
            card.ReadOnly = r.Locked || r.Hidden || r.State != OutingStates.Active;
        }
    }

    public static OutingPageDto ToPage(OutingPageRow r, OutingAccess access, DateTime nowUtc, string shareBase, string? ownerLockReason)
    {
        var viewer = Viewer(r, access, nowUtc);
        var myState = access.Role switch
        {
            OutingRole.Owner => OutingMyStates.Owner,
            OutingRole.Joined => OutingMyStates.Member,
            OutingRole.Invitee => OutingMyStates.Invited,
            _ => viewer.RequestId is not null ? OutingMyStates.Requested
                : viewer.NotOpenReason is not null ? OutingMyStates.NotOpen
                : OutingMyStates.None,
        };
        var page = new OutingPageDto();
        Fill(page, r, myState, nowUtc, ownerLockReason);
        page.About = r.About;
        page.Point = r.Kind == OutingKinds.Ride && r.MeetLatitude is { } mlat && r.MeetLongitude is { } mlng
            ? new GeoPointDto { Latitude = mlat, Longitude = mlng }
            : r.Kind == OutingKinds.Event && r.PlaceLatitude is { } plat && r.PlaceLongitude is { } plng
                ? new GeoPointDto { Latitude = plat, Longitude = plng }
                : new GeoPointDto { Latitude = r.CityLatitude, Longitude = r.CityLongitude };
        page.Meet = Meet(r);
        page.Place = r.Kind == OutingKinds.Event && r.PlaceName is { } pname
            ? new OutingPlaceLineDto { Name = pname, Detail = r.PlaceDetail }
            : null;
        page.Viewer = viewer;
        page.GoingPreview = Faces(r);
        page.ShareUrl = r.Visibility == OutingVisibilities.InviteOnly ? null : ShareUrl(shareBase, r.TripId);
        page.Version = r.EditVersion;
        page.Member = access.IsMember
            ? new OutingMemberBlockDto
            {
                ChatRoomId = r.ChatRoomId ?? Guid.Empty,
                ChatOpenUntil = r.State == OutingStates.Completed && r.CompletedAt is { } done ? OutingClock.ChatOpenUntil(Utc(done)) : null,
                WaitingRequests = access.Role == OutingRole.Owner ? r.Waiting ?? 0 : null,
                PlacesCount = r.PlacesCount,
                PlacesVersion = r.PlacesVersion,
                ExpenseCount = r.ExpenseCount,
                Adults = r.Adults,
                Children = r.Children,
                Hidden = r.Hidden,
                Arrange = Arrange(r, access.Role == OutingRole.Owner, nowUtc),
            }
            : null;
        return page;
    }

    // The meeting point of a ride; null for a plan and an event.
    public static OutingMeetDto? Meet(OutingCardRow r)
        => r.Kind == OutingKinds.Ride && r.MeetName is { } name && r.MeetLatitude is { } lat && r.MeetLongitude is { } lng
            ? new OutingMeetDto { Name = name, Detail = r.MeetDetail, Landmark = r.MeetLandmark ?? string.Empty, Latitude = lat, Longitude = lng }
            : null;

    // The stay and taxi card (TripArrangeRules). A member learns only whether to show it. A ride never has a taxi.
    private static OutingArrangeDto Arrange(OutingPageRow r, bool owner, DateTime nowUtc) => new()
    {
        Show = TripArrangeRules.Shown(r.Kind, r.DateMode, r.StartDate, r.EndDate, r.State == OutingStates.Completed,
            IstTime.TodayIst(nowUtc), owner, r.OwnerHasAny, r.WindowUntil),
        CanRequestTaxi = !owner ? null : r.Kind == OutingKinds.Ride ? false : TripArrangeRules.CanRequestTaxi(OutingFields.GoingCount(r.MemberCount), r.TaxiRequestActive),
    };

    public static string ShareUrl(string baseUrl, Guid tripId) => $"{baseUrl.Trim().TrimEnd('/')}/go/o/{tripId}";

    // The owner first, then Joined members in join order; nobody in a block with the viewer.
    private static IReadOnlyList<GoingFaceDto> Faces(OutingPageRow r)
    {
        var list = new List<GoingFaceDto>(OutingLimits.GoingPreviewMax)
        {
            new() { PhotoUrl = CloudinaryThumb.Apply(r.OwnerPhoto, CloudinaryThumb.PersonFace), Initial = Initial(r.OwnerName) },
        };
        foreach (var face in r.Faces)
        {
            var cut = face.IndexOf(FaceSep);
            var name = cut < 0 ? face : face[..cut];
            var photo = cut < 0 ? string.Empty : face[(cut + 1)..];
            list.Add(new GoingFaceDto
            {
                PhotoUrl = photo.Length == 0 ? null : CloudinaryThumb.Apply(photo, CloudinaryThumb.PersonFace),
                Initial = Initial(name),
            });
            if (list.Count == OutingLimits.GoingPreviewMax) break;
        }
        return list;
    }

    // canRequest (public), canJoin (friend of the owner on a friends outing) and the one reason when neither is possible.
    public static OutingViewerDto Viewer(OutingPageRow r, OutingAccess access, DateTime nowUtc)
    {
        var v = new OutingViewerDto { Role = access.ViewerRole ?? OutingViewerRoles.Visitor };
        if (access.Role == OutingRole.Invitee)
        {
            v.InviteMemberId = r.InviteMemberId;
            return v;
        }
        if (access.Role != OutingRole.Visitor) return v;

        if (r.MyRequestId is { } requestId)
        {
            v.RequestId = requestId;
            v.CanCancelRequest = true;
            return v;
        }
        var reason = NotOpenReason(r, nowUtc, out var availableAt);
        if (reason is not null)
        {
            v.NotOpenReason = reason;
            v.AvailableAt = availableAt;
            return v;
        }
        v.CanRequest = OutingAccessMatrix.VisitorCanRequest(r.Visibility);
        v.CanJoin = OutingAccessMatrix.VisitorCanJoin(r.Visibility, access.FriendOfOwner);
        return v;
    }

    public static string? NotOpenReason(OutingPageRow r, DateTime nowUtc, out DateTime? availableAt)
    {
        availableAt = null;
        if (r.State != OutingStates.Active || r.Locked || r.Hidden || !OutingClock.IsActive(r.State, ActiveEnd(r), nowUtc))
            return OutingNotOpenReasons.Closed;
        if (r.Banned) return OutingNotOpenReasons.CannotRejoin;
        if (!OutingGenderRule.CanJoin(r.JoinGender, r.ViewerGender, r.ViewerUnderReview)) return OutingNotOpenReasons.Gender;
        if (OutingFields.SeatsLeft(r.Seats, r.MemberCount) <= 0) return OutingNotOpenReasons.Full;
        if (r.MyDeclinedAt is { } declined && Utc(declined) + SocialLimits.AskAgainAfter > nowUtc)
        {
            availableAt = Utc(declined) + SocialLimits.AskAgainAfter;
            return OutingNotOpenReasons.AskAgainLater;
        }
        if (r.Visibility == OutingVisibilities.Public && r.RequestsFull) return OutingNotOpenReasons.RequestsFull;
        return null;
    }

    // The row does not carry EndsAt; an active row past its end is closed by the sweeper within 10 minutes.
    private static DateTime ActiveEnd(OutingPageRow r)
    {
        if (OutingKinds.IsTimed(r.Kind) && r.EventAt is { } at) return OutingClock.EndsAtEvent(Utc(at));
        if (r.DateMode == OutingDateModes.Rough && r.WindowUntil is { } until) return OutingClock.EndsAtRough(until);
        if (r.EndDate is { } end) return OutingClock.EndsAtExact(end);
        return DateTime.MaxValue;
    }
}
