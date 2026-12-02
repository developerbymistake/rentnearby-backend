using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// GET /trips/feed?kind&cityKey&who&near&cursor&limit. Shared id pages (OutingFeedCache, the same for every viewer) + ONE
// statement per page: cards joined to the owner and the viewer overlay (my member row, my latest request, no block with the
// owner or any member, LivePublic re-checked, the viewer's gender and event city). Only OutingSql.LivePublic rows ever enter a
// page, so a friends or private outing is never in a feed. No server text search; near me = catalog city keys.
public sealed class OutingFeedReader(
    ApplicationDbContext db, IServiceScopeFactory scopes, OutingFeedCache cache, ITripCityCatalog catalog, ISeekerLimits seekerLimits,
    IPaymentFeatureReader payment, OutingMetrics metrics, TimeProvider clock)
{
    public const int NearKeysMax = 40;

    private static readonly DateTime NewestAt = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid NewestId = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private static readonly DateTime OldestAt = new(1, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string FeedRow = $"{OutingSql.LivePublic("t")}";

    // ---------------------------------------------------------------- id pages (the same for every viewer)

    private static readonly string PlansAllSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Plan}' AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    // A literal 'F' so the planner can prove the partial predicate of ix_trips_feed_women.
    private static readonly string PlansWomenSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Plan}' AND t."JoinGender" = '{JoinGenders.Women}' AND {FeedRow}
          AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    private static readonly string PlansCitySql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Plan}' AND t."CityKey" = @city AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    // Near me: one bounded index range per city key (ix_trips_feed_city_plans), merged; never a sort above take x keys rows.
    private static readonly string PlansNearSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
          WHERE t."Kind" = '{OutingKinds.Plan}' AND t."CityKey" = k.key AND {FeedRow}
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
          ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take) x
        ORDER BY x."SortAt" DESC, x."Id" DESC LIMIT @take
        """;

    // Events: soonest first (ix_trips_feed_city_events).
    private static readonly string EventsCitySql = $"""
        SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND t."CityKey" = @city AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
        ORDER BY t."EventAt", t."Id" LIMIT @take
        """;

    private static readonly string EventsNearSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
          WHERE t."Kind" = '{OutingKinds.Event}' AND t."CityKey" = k.key AND {FeedRow}
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
          ORDER BY t."EventAt", t."Id" LIMIT @take) x
        ORDER BY x."SortAt", x."Id" LIMIT @take
        """;

    // Warm-up: the cities with the most live public events.
    private static readonly string TopEventCitiesSql = $"""
        SELECT t."CityKey" AS "Value" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND {FeedRow}
        GROUP BY t."CityKey" ORDER BY count(*) DESC, t."CityKey" LIMIT @take
        """;

    // ---------------------------------------------------------------- the one statement per page

    // Always one row: the viewer columns, then the card columns (all null when no id survives the overlay).
    public static readonly string OverlaySql = $"""
        SELECT v."UserId" AS "ViewerId", v."Gender" AS "ViewerGender", v."GenderReviewAt" AS "ViewerReviewAt",
               v."EventCityKey" AS "ViewerEventCityKey",
               c.*
        FROM (SELECT 1) one
        LEFT JOIN "UserProfiles" v ON v."UserId" = @me
        LEFT JOIN LATERAL (
          SELECT i.ord AS "Ord", t."Id" AS "TripId", t."Kind", t."Title", t."CityKey", t."CityName", t."StateName", t."DateMode",
                 t."StartDate", t."EndDate", t."WindowMonths", t."WindowUntil", t."EventAt", t."PlaceName", t."Seats", t."MemberCount",
                 t."JoinGender", t."State", t."CreatedAt",
                 o."Id" AS "OwnerId", COALESCE(o."Name", '') AS "OwnerName", o."ProfilePhotoUrl" AS "OwnerPhoto",
                 o."CompletedTripsCount" AS "OwnerTrips", op."HomeCityName" AS "OwnerHomeCity", op."BirthYear" AS "OwnerBirthYear",
                 op."BirthMonth" AS "OwnerBirthMonth", op."LastActiveDate" AS "OwnerLastActive",
                 {ActiveLines.PlusBadgeSql("o.\"Id\"", "op")} AS "OwnerPlus",
                 m."Status" AS "MyMember", (m."Status" = '{TripMemberStatuses.Invited}' AND m."InviteExpiresAt" > now()) AS "MyInviteLive",
                 rq."Status" AS "MyRequest", rq."DecidedAt" AS "MyRequestDecidedAt",
                 ((SELECT count(*) FROM (SELECT 1 FROM "TripJoinRequests" w WHERE w."TripId" = t."Id"
                     AND w."Status" = '{JoinRequestStatuses.Waiting}' LIMIT {OutingLimits.PendingRequestsMax}) wl)
                   >= {OutingLimits.PendingRequestsMax}) AS "RequestsFull"
          FROM unnest(@ids) WITH ORDINALITY AS i(id, ord)
          JOIN "Trips" t ON t."Id" = i.id
          JOIN "Users" o ON o."Id" = t."OwnerUserId" AND o."IsActive" AND o."RoleId" = {TravellerOnly.SeekerRoleSql}
          LEFT JOIN "UserProfiles" op ON op."UserId" = o."Id"
          LEFT JOIN "TripMembers" m ON m."TripId" = t."Id" AND m."UserId" = @me
          LEFT JOIN LATERAL (
            SELECT r."Status", r."DecidedAt" FROM "TripJoinRequests" r
            WHERE r."TripId" = t."Id" AND r."RequesterId" = @me ORDER BY r."CreatedAt" DESC LIMIT 1) rq ON TRUE
          WHERE {OutingSql.LivePublic("t")} AND NOT {OutingSql.IsOwner("t", "@me")}
            AND {OutingSql.NotBlocked("t", "@me")} AND {OutingSql.NoBlockWithMembers("t", "@me")}
        ) c ON TRUE
        ORDER BY c."Ord"
        """;

    public async Task<FeedOutcome> FeedAsync(Guid me, FeedQuery query, CancellationToken ct = default)
    {
        var started = clock.GetTimestamp();
        var cursor = query.Cursor;
        var depth = cursor?.Depth ?? 1;
        var limit = query.Limit;

        IReadOnlyList<long> nearKeys = [];
        if (query.Near)
        {
            var limits = await seekerLimits.GetAsync(me, ct);
            if (!limits.NearMe) return FeedOutcome.Plus(PlusFeatures.NearMe, limits);
            var keys = await NearKeysAsync(query.CityKey!.Value, query.Kind, ct);
            if (keys is null) return FeedOutcome.Fail(SocialErrorTypes.CityCatalogUnavailable);
            nearKeys = keys;
        }

        var spec = FeedPageSpec.Of(query, nearKeys);
        var cacheable = depth <= OutingLimits.CachedFeedPages && limit == OutingLimits.PageDefault;
        var key = OutingFeedKeys.Page(query.Kind, spec.Scope, query.Who, query.CursorText, limit);
        var page = await cache.GetAsync(key, cacheable, _ => LoadPageAsync(spec, query.Kind, cursor, depth, limit), ct);

        var rows = await db.Database.SqlQueryRaw<OverlayRow>(OverlaySql,
            Uuid("me", me), new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = page.Ids.ToArray() })
            .ToListAsync(ct);
        var viewer = rows.Count > 0 ? rows[0] : new OverlayRow();

        if (query.Kind == OutingKinds.Event)
        {
            if (viewer.ViewerEventCityKey is not { } home) return FeedOutcome.Fail(SocialErrorTypes.LocationRequired);
            if (home != query.CityKey)
            {
                var limits = await seekerLimits.GetAsync(me, ct);
                if (!limits.TravelMode) return FeedOutcome.Plus(PlusFeatures.TravelMode, limits);
            }
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var today = IstTime.TodayIst(now);
        var paymentOn = (await payment.GetAsync()).Enabled;
        var items = rows.Where(r => r.TripId is not null).Select(r => Card(r, viewer, paymentOn, now, today)).ToList();
        metrics.FeedServed(clock.GetElapsedTime(started), items.Count, page.Ids.Count);
        return FeedOutcome.Success(new PageDto<OutingCardDto> { Items = items, NextCursor = page.NextCursor });
    }

    // Before the instance reports ready: the plans "all" first page and the events first page of the busiest cities.
    public async Task WarmAsync(int topCities, CancellationToken ct)
    {
        var plans = new FeedQuery(OutingKinds.Plan, null, null, false, null, null, OutingLimits.PageDefault);
        await cache.WarmAsync(OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.ScopeAll, null, null, OutingLimits.PageDefault),
            _ => LoadPageAsync(FeedPageSpec.Of(plans, []), OutingKinds.Plan, null, 1, OutingLimits.PageDefault), ct);
        var cities = await db.Database.SqlQueryRaw<long>(TopEventCitiesSql, Int("take", topCities)).ToListAsync(ct);
        foreach (var city in cities) // batch-loop: at most topCities (20) first pages, once at startup
        {
            var events = new FeedQuery(OutingKinds.Event, city, null, false, null, null, OutingLimits.PageDefault);
            await cache.WarmAsync(OutingFeedKeys.Page(OutingKinds.Event, OutingFeedKeys.CityScope(city), null, null, OutingLimits.PageDefault),
                _ => LoadPageAsync(FeedPageSpec.Of(events, []), OutingKinds.Event, null, 1, OutingLimits.PageDefault), ct);
        }
    }

    private async Task<FeedIdPage> LoadPageAsync(FeedPageSpec spec, string kind, FeedCursor? cursor, int depth, int limit)
    {
        var at = cursor?.At ?? (kind == OutingKinds.Event ? OldestAt : NewestAt);
        var id = cursor?.Id ?? (kind == OutingKinds.Event ? Guid.Empty : NewestId);
        List<NpgsqlParameter> ps =
        [
            At("at", at), Uuid("id", id), Int("take", limit + 1),
            new("who", NpgsqlDbType.Text) { Value = (object?)spec.WhoResidual ?? DBNull.Value },
        ];
        if (spec.CityKey is { } city) ps.Add(new NpgsqlParameter("city", NpgsqlDbType.Bigint) { Value = city });
        if (spec.Keys.Count > 0) ps.Add(new NpgsqlParameter("keys", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = spec.Keys.ToArray() });
        var sql = spec.Shape switch
        {
            FeedShape.PlansWomen => PlansWomenSql,
            FeedShape.PlansCity => PlansCitySql,
            FeedShape.PlansNear => PlansNearSql,
            FeedShape.EventsCity => EventsCitySql,
            FeedShape.EventsNear => EventsNearSql,
            _ => PlansAllSql,
        };
        // Shared by every waiting viewer: its own context, never cancelled by the request that happened to start it.
        await using var scope = scopes.CreateAsyncScope();
        var pageDb = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await pageDb.Database.SqlQueryRaw<IdRow>(sql, ps.ToArray()).ToListAsync(CancellationToken.None);
        metrics.PageQuery();
        var take = rows.Take(limit).ToList();
        var next = rows.Count > limit && take.Count > 0 ? KeysetCursor.Sign(take[^1].SortAt, take[^1].Id, depth + 1) : null;
        return new FeedIdPage(take.Select(r => r.Id).ToList(), next);
    }

    // Catalog cities within the near radius of the centre city (the nearest NearKeysMax, the centre included). Null = catalog down.
    private async Task<IReadOnlyList<long>?> NearKeysAsync(long center, string kind, CancellationToken ct)
    {
        var snapshot = await catalog.GetAsync(ct);
        if (snapshot is null) return null;
        var origin = snapshot.Cities.FirstOrDefault(c => c.CityKey == center);
        if (origin is null) return [center];
        var radius = kind == OutingKinds.Event ? OutingLimits.EventsNearKm : OutingLimits.PlansNearKm;
        return NearCityKeys(origin, snapshot.Cities, radius, NearKeysMax);
    }

    public static IReadOnlyList<long> NearCityKeys(TripCityInfo origin, IEnumerable<TripCityInfo> cities, double radiusKm, int max)
        => cities
            .Select(c => (c.CityKey, Km: c.CityKey == origin.CityKey ? 0 : DistanceKm(origin.Latitude, origin.Longitude, c.Latitude, c.Longitude)))
            .Where(x => x.Km <= radiusKm)
            .OrderBy(x => x.Km).ThenBy(x => x.CityKey)
            .Take(max)
            .Select(x => x.CityKey)
            .OrderBy(k => k)
            .ToList();

    public static double DistanceKm(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6371.0088;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLng = (lng2 - lng1) * Math.PI / 180;
        var a = Math.Pow(Math.Sin(dLat / 2), 2)
                + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Pow(Math.Sin(dLng / 2), 2);
        return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    // A feed card for a non-owner viewer: readOnly false (LivePublic), no lock fields, visibility public.
    public static OutingCardDto Card(OverlayRow r, OverlayRow viewer, bool paymentOn, DateTime nowUtc, DateOnly todayIst)
    {
        var seats = r.Seats ?? 0;
        var members = r.MemberCount ?? 0;
        return new OutingCardDto
        {
            TripId = r.TripId!.Value,
            Kind = OutingKinds.ToWire(r.Kind!),
            Title = r.Title ?? string.Empty,
            City = new CityRefDto { Key = r.CityKey ?? 0, Name = r.CityName ?? string.Empty, State = r.StateName },
            When = When(r),
            PlaceName = r.Kind == OutingKinds.Event ? r.PlaceName : null,
            Seats = seats,
            SeatsLeft = Math.Max(0, seats - members),
            GoingCount = members + 1,
            JoinGender = r.JoinGender ?? JoinGenders.Anyone,
            Visibility = OutingVisibilities.WirePublic,
            Owner = Owner(r, paymentOn, nowUtc, todayIst),
            MyState = MyState(r, viewer, nowUtc),
            Status = OutingWireStatuses.Of(r.State ?? OutingStates.Active, r.Kind!, r.DateMode, r.StartDate, r.EndDate, todayIst),
            ReadOnly = false,
            CreatedAt = DateTime.SpecifyKind(r.CreatedAt ?? default, DateTimeKind.Utc),
        };
    }

    public static OutingWhenDto When(OverlayRow r)
    {
        if (r.Kind == OutingKinds.Event)
            return new OutingWhenDto { Mode = OutingDateModes.WireAt, EventAt = r.EventAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null };
        if (r.DateMode == OutingDateModes.Rough)
            return new OutingWhenDto { Mode = OutingDateModes.WireRough, Months = r.WindowMonths, WindowUntil = r.WindowUntil };
        return new OutingWhenDto { Mode = OutingDateModes.WireExact, StartDate = r.StartDate, EndDate = r.EndDate };
    }

    // Member > invited > requested > not open (gender, full, requests full, asked again too soon, removed) > none.
    public static string MyState(OverlayRow r, OverlayRow viewer, DateTime nowUtc)
    {
        if (r.MyMember == TripMemberStatuses.Joined) return OutingMyStates.Member;
        if (r.MyInviteLive == true) return OutingMyStates.Invited;
        if (r.MyRequest == JoinRequestStatuses.Waiting) return OutingMyStates.Requested;
        var notOpen = !OutingGenderRule.CanJoin(r.JoinGender ?? JoinGenders.Anyone, viewer.ViewerGender, viewer.ViewerReviewAt is not null)
                      || (r.MemberCount ?? 0) >= (r.Seats ?? 0)
                      || r.RequestsFull == true
                      || r.MyMember == TripMemberStatuses.Removed
                      || (r.MyRequest == JoinRequestStatuses.Declined && r.MyRequestDecidedAt is { } decided
                          && DateTime.SpecifyKind(decided, DateTimeKind.Utc) > nowUtc - SocialLimits.AskAgainAfter);
        return notOpen ? OutingMyStates.NotOpen : OutingMyStates.None;
    }

    private static PersonLiteDto Owner(OverlayRow r, bool paymentOn, DateTime nowUtc, DateOnly todayIst) => new()
    {
        UserId = r.OwnerId!.Value,
        Name = r.OwnerName ?? string.Empty,
        PhotoUrl = CloudinaryThumb.Apply(r.OwnerPhoto, CloudinaryThumb.PersonFace),
        Initial = Initial(r.OwnerName),
        Age = r.OwnerBirthYear is > 0 && r.OwnerBirthMonth is > 0 ? OutingClock.Age(r.OwnerBirthYear.Value, r.OwnerBirthMonth.Value, todayIst) : null,
        HomeCity = r.OwnerHomeCity,
        Level = TravelLevels.Level(r.OwnerTrips ?? 0),
        Plus = ActiveLines.Badge(paymentOn, r.OwnerPlus == true),
        ActiveLine = ActiveLines.Of(r.OwnerLastActive, todayIst),
    };

    private static string Initial(string? name)
    {
        var t = name?.Trim();
        return string.IsNullOrEmpty(t) ? "?" : char.ToUpperInvariant(t[0]).ToString();
    }

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    private static NpgsqlParameter Int(string name, int value) => new(name, NpgsqlDbType.Integer) { Value = value };

    private static NpgsqlParameter At(string name, DateTime value)
        => new(name, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(value, DateTimeKind.Utc) };

    private sealed class IdRow
    {
        public Guid Id { get; set; }
        public DateTime SortAt { get; set; }
    }

    public sealed class OverlayRow
    {
        public Guid? ViewerId { get; set; }
        public string? ViewerGender { get; set; }
        public DateTime? ViewerReviewAt { get; set; }
        public long? ViewerEventCityKey { get; set; }
        public long? Ord { get; set; }
        public Guid? TripId { get; set; }
        public string? Kind { get; set; }
        public string? Title { get; set; }
        public long? CityKey { get; set; }
        public string? CityName { get; set; }
        public string? StateName { get; set; }
        public string? DateMode { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public short? WindowMonths { get; set; }
        public DateOnly? WindowUntil { get; set; }
        public DateTime? EventAt { get; set; }
        public string? PlaceName { get; set; }
        public short? Seats { get; set; }
        public short? MemberCount { get; set; }
        public string? JoinGender { get; set; }
        public string? State { get; set; }
        public DateTime? CreatedAt { get; set; }
        public Guid? OwnerId { get; set; }
        public string? OwnerName { get; set; }
        public string? OwnerPhoto { get; set; }
        public int? OwnerTrips { get; set; }
        public string? OwnerHomeCity { get; set; }
        public short? OwnerBirthYear { get; set; }
        public short? OwnerBirthMonth { get; set; }
        public DateOnly? OwnerLastActive { get; set; }
        public bool? OwnerPlus { get; set; }
        public string? MyMember { get; set; }
        public bool? MyInviteLive { get; set; }
        public string? MyRequest { get; set; }
        public DateTime? MyRequestDecidedAt { get; set; }
        public bool? RequestsFull { get; set; }
    }
}

// A read cursor: the keyset position and the page number it opens.
public sealed record FeedCursor(DateTime At, Guid Id, int Depth);

// kind = OutingKinds code; who = JoinGenders code or null; cityKey required for events and for near.
public sealed record FeedQuery(string Kind, long? CityKey, string? Who, bool Near, FeedCursor? Cursor, string? CursorText, int Limit);

public enum FeedShape
{
    PlansAll,
    PlansWomen,
    PlansCity,
    PlansNear,
    EventsCity,
    EventsNear,
}

// Which statement serves the page and the cache scope it is stored under ("all", "c{cityKey}", "n{cityKey}").
public sealed record FeedPageSpec(FeedShape Shape, string Scope, long? CityKey, IReadOnlyList<long> Keys, string? WhoResidual)
{
    public static FeedPageSpec Of(FeedQuery q, IReadOnlyList<long> nearKeys)
    {
        if (q.Kind == OutingKinds.Event)
            return q.Near
                ? new FeedPageSpec(FeedShape.EventsNear, OutingFeedKeys.NearScope(q.CityKey!.Value), null, nearKeys, q.Who)
                : new FeedPageSpec(FeedShape.EventsCity, OutingFeedKeys.CityScope(q.CityKey!.Value), q.CityKey, [], q.Who);
        if (q.Near) return new FeedPageSpec(FeedShape.PlansNear, OutingFeedKeys.NearScope(q.CityKey!.Value), null, nearKeys, q.Who);
        if (q.CityKey is { } city) return new FeedPageSpec(FeedShape.PlansCity, OutingFeedKeys.CityScope(city), city, [], q.Who);
        return q.Who == JoinGenders.Women
            ? new FeedPageSpec(FeedShape.PlansWomen, OutingFeedKeys.ScopeAll, null, [], null)
            : new FeedPageSpec(FeedShape.PlansAll, OutingFeedKeys.ScopeAll, null, [], q.Who);
    }
}

public sealed record FeedOutcome(PageDto<OutingCardDto>? Page, string? ErrorType, object? ErrorData)
{
    public bool Ok => Page is not null;

    public static FeedOutcome Success(PageDto<OutingCardDto> page) => new(page, null, null);

    public static FeedOutcome Fail(string type, object? data = null) => new(null, type, data);

    public static FeedOutcome Plus(string feature, SeekerLimits limits)
        => Fail(SocialErrorTypes.PlusRequired, new { feature, canUpgrade = limits.CanUpgrade, planState = limits.PlanState });
}
