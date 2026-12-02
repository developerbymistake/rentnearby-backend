using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Repositories;

// Public = Status Approved AND IsAvailable AND not deleted (literal in raw SQL so the planner can
// match the ix_taxilistings_browse_* / ix_taxilistings_public_id partial filters).
public class TaxiListingRepository(ApplicationDbContext context) : Repository<TaxiListing>(context), ITaxiListingRepository
{
    public async Task<TaxiListing?> GetLiveByUserAsync(Guid userId)
        => await _dbSet
            .Include(t => t.VehicleType)
            .Include(t => t.District)
            .Include(t => t.City)
            .Include(t => t.Routes.OrderBy(r => r.RouteIndex))
            .Include(t => t.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.UserId == userId && !t.IsDeleted);

    public async Task<string?> GetStatusByUserAsync(Guid userId)
        => await _dbSet
            .AsNoTracking()
            .Where(t => t.UserId == userId && !t.IsDeleted)
            .Select(t => t.Status)
            .FirstOrDefaultAsync();

    public async Task<bool> HasEverApprovedAsync(Guid userId)
        => await _dbSet.AnyAsync(t => t.UserId == userId && t.EverApproved);

    public async Task<bool> HasDeletedAsync(Guid userId)
        => await _dbSet.AnyAsync(x => x.UserId == userId && x.IsDeleted);

    // FB-33: one projected statement on IX_TaxiListings_UserId_IsDeleted instead of four.
    public async Task<OwnerListingFacts> GetOwnerFactsAsync(Guid userId)
        => OwnerListingFacts.Of(await _dbSet.AsNoTracking().Where(t => t.UserId == userId)
            .Select(t => new OwnerListingFacts.Row(t.Status, t.IsDeleted, t.SubmittedAt, t.EverApproved)).ToListAsync(), TaxiStatuses.Draft);

    public async Task<bool> HasSubmittedHistoryAsync(Guid userId)
        => await _dbSet.AnyAsync(t => t.UserId == userId
            && (t.Status != TaxiStatuses.Draft || t.SubmittedAt != null || t.EverApproved));

    // Row-locks every row of the user and bumps xmin, so a concurrent tracked write fails as a concurrency conflict.
    public async Task<int> TouchAllByUserAsync(Guid userId)
        => await _dbSet
            .Where(t => t.UserId == userId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.UpdatedAt, DateTime.UtcNow));

    public async Task<TaxiListing?> GetByIdWithAllAsync(Guid id)
        => await _dbSet
            .AsNoTracking()
            .Include(t => t.User)
            .Include(t => t.VehicleType)
            .Include(t => t.District)
            .Include(t => t.City)
            .Include(t => t.Routes.OrderBy(r => r.RouteIndex))
            .Include(t => t.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == id && !t.IsDeleted);

    public async Task<TaxiListing?> GetBySlugWithAllAsync(string slug)
        => await _dbSet
            .AsNoTracking()
            .Include(t => t.User)
            .Include(t => t.VehicleType)
            .Include(t => t.District)
            .Include(t => t.City)
            .Include(t => t.Routes.OrderBy(r => r.RouteIndex))
            .Include(t => t.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Slug == slug && !t.IsDeleted && t.Status == TaxiStatuses.Approved && t.IsAvailable);

    public async Task<TaxiListing?> GetByIdForAdminAsync(Guid id)
        => await _dbSet
            .AsNoTracking()
            .Include(t => t.User)
            .Include(t => t.VehicleType)
            .Include(t => t.District)
            .Include(t => t.City)
            .Include(t => t.Routes.OrderBy(r => r.RouteIndex))
            .Include(t => t.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == id);

    public async Task<bool> IsPlateTakenAsync(string numberPlate, Guid exceptUserId)
        => await _dbSet
            .AsNoTracking()
            .AnyAsync(t => t.NumberPlate == numberPlate && !t.IsDeleted && t.UserId != exceptUserId);

    private sealed record LocalRow(
        Guid Id, string? DriverName, string? VehicleTypeName, string? VehicleCategory, short? Seats,
        string? NumberPlate, Guid? CityId, string? CityName, string? DistrictName, int? MinFare, int RouteCount, DateTime CreatedAt,
        short PriorityRank, bool IsFeatured, int? LocalDayRate, int? LocalDayKm, int TripLeadsReceived, int TripLeadsAnsweredInApp,
        string? DisplayPhotoUrl);

    // Upper bound of drivers ranked in memory for one trip day (the SQL order already puts fitting drivers first).
    private const int RankPool = 500;

    public Task<(IReadOnlyList<TaxiBrowseDto> Items, bool HasMore)> BrowseLocalPagedAsync(
        Guid districtId, Guid? cityId, string? category, int page, int pageSize, bool cityOnly = false, bool localRateOnly = false)
        => BrowseLocalPagedAsync(districtId, cityId, category, page, pageSize, cityOnly, localRateOnly, null);

    // need: a trip day's group, km and start point; null or empty keeps the plain order (rank, city, rate).
    public async Task<(IReadOnlyList<TaxiBrowseDto> Items, bool HasMore)> BrowseLocalPagedAsync(
        Guid districtId, Guid? cityId, string? category, int page, int pageSize, bool cityOnly, bool localRateOnly,
        TaxiLocalNeed? need, DateOnly? day = null)
    {
        var query = _dbSet
            .AsNoTracking()
            .Where(t => t.Status == TaxiStatuses.Approved && t.IsAvailable && !t.IsDeleted && t.DistrictId == districtId);
        if (day is { } d)
            query = query.Where(RentNearBy.Infrastructure.Services.TaxiAvailability.FreeOn(context, d));
        if (category != null)
            query = query.Where(t => t.VehicleType != null && t.VehicleType.Category == category);
        if (cityOnly && cityId.HasValue)
            query = query.Where(t => t.CityId == cityId);
        if (localRateOnly)
            query = query.Where(t => t.LocalDayRate != null);

        if (need is { IsEmpty: false })
            return await BrowseLocalForNeedAsync(query, cityId, page, pageSize, localRateOnly, need);

        var ordered = query
            .OrderByDescending(t => t.PriorityRank)
            .ThenBy(t => cityId != null && t.CityId == cityId ? 0 : 1);
        var rows = await (localRateOnly ? ordered.ThenBy(t => t.LocalDayRate) : ordered.ThenBy(t => t.MinFare))
            .ThenBy(t => t.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize + 1)
            .Select(t => new LocalRow(
                t.Id,
                t.User.Name,
                t.VehicleType != null ? t.VehicleType.Name : null,
                t.VehicleType != null ? t.VehicleType.Category : null,
                t.Seats,
                t.NumberPlate,
                t.CityId,
                t.City != null ? t.City.Name : null,
                t.District != null ? t.District.Name : null,
                t.MinFare,
                t.Routes.Count,
                t.CreatedAt,
                t.PriorityRank,
                t.IsFeatured,
                t.LocalDayRate,
                t.LocalDayKm,
                t.TripLeadsReceived,
                t.TripLeadsAnsweredInApp,
                t.DisplayPhotoUrl))
            .ToListAsync();

        var hasMore = rows.Count > pageSize;
        var items = rows.Take(pageSize).Select(r => new TaxiBrowseDto
        {
            Id = r.Id,
            DriverName = r.DriverName,
            VehicleTypeName = r.VehicleTypeName,
            VehicleCategory = r.VehicleCategory,
            Seats = r.Seats,
            PlateDisplay = TaxiPlate.Format(r.NumberPlate),
            DisplayPhotoUrl = CloudinaryThumb.Apply(r.DisplayPhotoUrl, CloudinaryThumb.TaxiFace),
            CityId = r.CityId,
            CityName = r.CityName,
            DistrictName = r.DistrictName,
            MinFare = r.MinFare,
            LocalDayRate = r.LocalDayRate,
            LocalDayKm = r.LocalDayKm,
            TripReplyLabel = TaxiTripReplyLabels.Of(r.TripLeadsReceived, r.TripLeadsAnsweredInApp),
            RouteCount = r.RouteCount,
            PriorityRank = r.PriorityRank,
            IsFeatured = r.IsFeatured,
            CreatedAt = r.CreatedAt,
        }).ToList();
        return (items, hasMore);
    }

    // sqrt 2 = the old square's corner; +1 % for the spheroid vs the sphere of the old box maths.
    public const double NearBoxCover = 1.4142135623730951 * 1.01;

    // Circle on the GiST Location column (radius x sqrt 2 covers the old square box); keyset (rank DESC, fare, Id), no OFFSET.
    public async Task<IReadOnlyList<(TaxiBrowseDto Item, double Lat, double Lng)>> BrowseLocalNearAsync(
        double lat, double lng, double radiusKm, bool localRateOnly, int take, TaxiNearCursor? after = null, DateOnly? day = null)
    {
        var rows = await NearQuery(lat, lng, radiusKm, localRateOnly, after, day)
            .Take(take)
            .Select(t => new
            {
                Row = new LocalRow(
                    t.Id, t.User.Name, t.VehicleType != null ? t.VehicleType.Name : null, t.VehicleType != null ? t.VehicleType.Category : null,
                    t.Seats, t.NumberPlate, t.CityId, t.City != null ? t.City.Name : null, t.District != null ? t.District.Name : null,
                    t.MinFare, t.Routes.Count, t.CreatedAt, t.PriorityRank, t.IsFeatured, t.LocalDayRate, t.LocalDayKm,
                    t.TripLeadsReceived, t.TripLeadsAnsweredInApp, t.DisplayPhotoUrl),
                Lat = t.Latitude!.Value,
                Lng = t.Longitude!.Value,
            })
            .ToListAsync();

        return rows.Select(x => (new TaxiBrowseDto
        {
            Id = x.Row.Id, DriverName = x.Row.DriverName, VehicleTypeName = x.Row.VehicleTypeName, VehicleCategory = x.Row.VehicleCategory,
            Seats = x.Row.Seats, PlateDisplay = TaxiPlate.Format(x.Row.NumberPlate),
            DisplayPhotoUrl = CloudinaryThumb.Apply(x.Row.DisplayPhotoUrl, CloudinaryThumb.TaxiFace), CityId = x.Row.CityId, CityName = x.Row.CityName,
            DistrictName = x.Row.DistrictName, MinFare = x.Row.MinFare, LocalDayRate = x.Row.LocalDayRate, LocalDayKm = x.Row.LocalDayKm,
            TripReplyLabel = TaxiTripReplyLabels.Of(x.Row.TripLeadsReceived, x.Row.TripLeadsAnsweredInApp),
            RouteCount = x.Row.RouteCount, PriorityRank = x.Row.PriorityRank, IsFeatured = x.Row.IsFeatured, CreatedAt = x.Row.CreatedAt,
        }, (double)x.Lat, (double)x.Lng)).ToList();
    }

    internal IQueryable<TaxiListing> NearQuery(double lat, double lng, double radiusKm, bool localRateOnly, TaxiNearCursor? after, DateOnly? day)
    {
        var centre = new NetTopologySuite.Geometries.Point(lng, lat) { SRID = 4326 };
        var meters = radiusKm * 1000 * NearBoxCover;

        var query = _dbSet
            .AsNoTracking()
            .Where(t => t.Status == TaxiStatuses.Approved && t.IsAvailable && !t.IsDeleted
                && t.Latitude != null && t.Longitude != null
                && EF.Property<NetTopologySuite.Geometries.Point?>(t, "Location")!.IsWithinDistance(centre, meters));
        if (localRateOnly) query = query.Where(t => t.LocalDayRate != null);
        if (day is { } d)
            query = query.Where(RentNearBy.Infrastructure.Services.TaxiAvailability.FreeOn(context, d));

        if (after is { } c)
        {
            var (r, f, id) = (c.Rank, c.Fare, c.Id);
            query = localRateOnly
                ? query.Where(t => t.PriorityRank < r || (t.PriorityRank == r
                    && ((t.LocalDayRate ?? int.MaxValue) > f || ((t.LocalDayRate ?? int.MaxValue) == f && t.Id.CompareTo(id) > 0))))
                : query.Where(t => t.PriorityRank < r || (t.PriorityRank == r
                    && ((t.MinFare ?? int.MaxValue) > f || ((t.MinFare ?? int.MaxValue) == f && t.Id.CompareTo(id) > 0))));
        }

        var ordered = query.OrderByDescending(t => t.PriorityRank);
        return (localRateOnly ? ordered.ThenBy(t => t.LocalDayRate ?? int.MaxValue) : ordered.ThenBy(t => t.MinFare ?? int.MaxValue))
            .ThenBy(t => t.Id);
    }

    private async Task<(IReadOnlyList<TaxiBrowseDto> Items, bool HasMore)> BrowseLocalForNeedAsync(
        IQueryable<TaxiListing> query, Guid? cityId, int page, int pageSize, bool localRateOnly, TaxiLocalNeed need)
    {
        var people = need.People;
        var dayKm = need.DayKm;
        var ordered = query
            .OrderByDescending(t => people <= 0 || (t.Seats != null && t.Seats >= people))
            .ThenByDescending(t => dayKm <= 0 || (t.LocalDayKm != null && t.LocalDayKm >= dayKm))
            .ThenByDescending(t => t.PriorityRank)
            .ThenBy(t => cityId != null && t.CityId == cityId ? 0 : 1);
        var pool = await (localRateOnly ? ordered.ThenBy(t => t.LocalDayRate) : ordered.ThenBy(t => t.MinFare))
            .ThenBy(t => t.Id)
            .Take(RankPool)
            .Select(t => new
            {
                Row = new LocalRow(
                    t.Id,
                    t.User.Name,
                    t.VehicleType != null ? t.VehicleType.Name : null,
                    t.VehicleType != null ? t.VehicleType.Category : null,
                    t.Seats,
                    t.NumberPlate,
                    t.CityId,
                    t.City != null ? t.City.Name : null,
                    t.District != null ? t.District.Name : null,
                    t.MinFare,
                    t.Routes.Count,
                    t.CreatedAt,
                    t.PriorityRank,
                    t.IsFeatured,
                    t.LocalDayRate,
                    t.LocalDayKm,
                    t.TripLeadsReceived,
                    t.TripLeadsAnsweredInApp,
                    t.DisplayPhotoUrl),
                t.Latitude,
                t.Longitude,
            })
            .ToListAsync();

        var rows = pool.ToDictionary(p => p.Row.Id, p => p.Row);
        var ranked = TaxiLocalRanking.Rank(
            pool.Select(p => new TaxiLocalCandidate(
                p.Row.Id, p.Row.Seats, p.Row.LocalDayRate, p.Row.LocalDayKm,
                p.Row.PriorityRank, cityId != null && p.Row.CityId == cityId,
                p.Latitude is { } lat ? (double)lat : null, p.Longitude is { } lng ? (double)lng : null)),
            need);
        if (need.PickupLimitKm is { } limit)
            ranked = ranked.Where(x => x.Fit.PickupKm is not { } km || km <= limit).ToList();

        var skip = (page - 1) * pageSize;
        var items = ranked.Skip(skip).Take(pageSize).Select(x =>
        {
            var r = rows[x.Taxi.Id];
            return new TaxiBrowseDto
            {
                Id = r.Id,
                DriverName = r.DriverName,
                VehicleTypeName = r.VehicleTypeName,
                VehicleCategory = r.VehicleCategory,
                Seats = r.Seats,
                PlateDisplay = TaxiPlate.Format(r.NumberPlate),
                DisplayPhotoUrl = CloudinaryThumb.Apply(r.DisplayPhotoUrl, CloudinaryThumb.TaxiFace),
                CityId = r.CityId,
                CityName = r.CityName,
                DistrictName = r.DistrictName,
                MinFare = r.MinFare,
                LocalDayRate = r.LocalDayRate,
                LocalDayKm = r.LocalDayKm,
                TripReplyLabel = TaxiTripReplyLabels.Of(r.TripLeadsReceived, r.TripLeadsAnsweredInApp),
                RouteCount = r.RouteCount,
                PriorityRank = r.PriorityRank,
                IsFeatured = r.IsFeatured,
                CreatedAt = r.CreatedAt,
                TripSeatsFit = x.Fit.SeatsFit,
                TripCars = x.Fit.Cars,
                TripDayCost = x.Fit.DayCost,
                TripExtraKm = x.Fit.ExtraKm,
                TripPickupKm = x.Fit.PickupKm,
            };
        }).ToList();
        return (items, ranked.Count > skip + items.Count);
    }

    private sealed record SearchRow(
        Guid Id, string? DriverName, string? VehicleTypeName, string? VehicleCategory, short? Seats,
        string? NumberPlate, string? CityName, string? DistrictName, int? MinFare, DateTime CreatedAt,
        long RouteCount, int MatchedFare, string MatchedFromName, string MatchedToName, string MatchedTripType,
        bool MatchReversed, short PriorityRank, bool IsFeatured, string? DisplayPhotoUrl);

    // Route match runs first over TaxiRoutes (the two GiST indexes drive the ST_DWithin pairs), one
    // row per taxi via DISTINCT ON (direct before reverse, then cheapest), then the public filter and
    // paging, paid rank first. A reversed match swaps the stored names so they follow the traveller's direction.
    // day: the availability rule of that IST day (TaxiAvailabilitySql); cheapest: fare first (contract R12).
    private static string RouteMatchCte(bool byCity) => byCity ? CityMatchCte : PinMatchCte;

    // Popular route mode: the city-key pair of PopularRouteReader.Sql (ix_taxiroutes_to_from_city), so the card count and this list agree.
    private const string CityMatchCte = """
        WITH matched AS (
            SELECT r."TaxiListingId", r."Fare", r."TripType",
                   CASE WHEN m.direct THEN r."FromName" ELSE r."ToName"   END AS "FromName",
                   CASE WHEN m.direct THEN r."ToName"   ELSE r."FromName" END AS "ToName",
                   NOT m.direct AS "Reversed"
            FROM "TaxiRoutes" r
            CROSS JOIN LATERAL (
                SELECT (r."FromCityKey" = @fromCity AND r."ToCityKey" = @toCity) AS direct
            ) m
            WHERE NOT r."HiddenByPlan" AND r."ToCityKey" IS NOT NULL AND r."FromCityKey" IS NOT NULL
              AND ((r."ToCityKey" = @toCity AND r."FromCityKey" = @fromCity)
                OR (r."ToCityKey" = @fromCity AND r."FromCityKey" = @toCity))
        ),
        best AS (
            SELECT DISTINCT ON ("TaxiListingId") *
            FROM matched
            ORDER BY "TaxiListingId", "Reversed", "Fare"
        )
        """;

    private const string PinMatchCte = """
        WITH q AS (
            SELECT ST_MakePoint(@fromLng, @fromLat)::geography AS f,
                   ST_MakePoint(@toLng, @toLat)::geography     AS t
        ),
        matched AS (
            SELECT r."TaxiListingId", r."Fare", r."TripType",
                   CASE WHEN m.direct THEN r."FromName" ELSE r."ToName"   END AS "FromName",
                   CASE WHEN m.direct THEN r."ToName"   ELSE r."FromName" END AS "ToName",
                   NOT m.direct AS "Reversed"
            FROM "TaxiRoutes" r
            CROSS JOIN q
            CROSS JOIN LATERAL (
                SELECT (ST_DWithin(r."FromPoint", q.f, @radius) AND ST_DWithin(r."ToPoint", q.t, @radius)) AS direct
            ) m
            WHERE NOT r."HiddenByPlan"
              AND ((ST_DWithin(r."FromPoint", q.f, @radius) AND ST_DWithin(r."ToPoint", q.t, @radius))
               OR (ST_DWithin(r."FromPoint", q.t, @radius) AND ST_DWithin(r."ToPoint", q.f, @radius)))
        ),
        best AS (
            SELECT DISTINCT ON ("TaxiListingId") *
            FROM matched
            ORDER BY "TaxiListingId", "Reversed", "Fare"
        )
        """;

    private static string RoutePublicJoin(bool withDay) =>
        """JOIN "TaxiListings" t ON t."Id" = b."TaxiListingId" AND t."Status" = 'Approved' AND t."IsAvailable" = TRUE AND t."IsDeleted" = FALSE"""
        + (withDay ? " AND " + RentNearBy.Infrastructure.Services.TaxiAvailabilitySql.FreeOn("t", RentNearBy.Infrastructure.Services.TaxiAvailabilitySql.DayParameter) : "");

    internal static string RouteSearchSql(bool withDay, bool cheapest, bool byCity = false) => RouteMatchCte(byCity) + $"""
        SELECT t."Id",
               u."Name"      AS "DriverName",
               v."Name"      AS "VehicleTypeName",
               v."Category"  AS "VehicleCategory",
               t."Seats",
               t."NumberPlate",
               c."Name"      AS "CityName",
               d."Name"      AS "DistrictName",
               t."MinFare",
               t."CreatedAt",
               (SELECT COUNT(*) FROM "TaxiRoutes" rc WHERE rc."TaxiListingId" = t."Id" AND NOT rc."HiddenByPlan") AS "RouteCount",
               b."Fare"      AS "MatchedFare",
               b."FromName"  AS "MatchedFromName",
               b."ToName"    AS "MatchedToName",
               b."TripType"  AS "MatchedTripType",
               b."Reversed"  AS "MatchReversed",
               t."PriorityRank",
               t."IsFeatured",
               t."DisplayPhotoUrl"
        FROM best b
        {RoutePublicJoin(withDay)}
        JOIN "Users" u ON u."Id" = t."UserId"
        JOIN "TaxiVehicleTypes" v ON v."Id" = t."VehicleTypeId"
        LEFT JOIN "Cities" c ON c."Id" = t."CityId"
        LEFT JOIN "Districts" d ON d."Id" = t."DistrictId"
        WHERE (@category::text IS NULL OR v."Category" = @category::text)
        ORDER BY {(cheapest ? "b.\"Fare\", b.\"Reversed\", t.\"PriorityRank\" DESC, t.\"Id\"" : "t.\"PriorityRank\" DESC, b.\"Reversed\", b.\"Fare\", t.\"Id\"")}
        OFFSET @offset LIMIT @take
        """;

    // freeCount (contract R12): distinct taxis of the whole onRoute set for the day plus the given (already filtered) passing ids.
    internal static string RouteFreeCountSql(bool withDay, bool byCity = false) => RouteMatchCte(byCity) + $"""
        SELECT count(*)::int AS "Value" FROM (
            SELECT t."Id"
            FROM best b
            {RoutePublicJoin(withDay)}
            JOIN "TaxiVehicleTypes" v ON v."Id" = t."VehicleTypeId"
            WHERE (@category::text IS NULL OR v."Category" = @category::text)
            UNION
            SELECT x FROM unnest(@extra) AS x
        ) ids
        """;

    internal static List<Npgsql.NpgsqlParameter> RouteParameters(
        double fromLat, double fromLng, double toLat, double toLng, string? category, DateOnly? day, TaxiRouteCityPair? cities = null)
    {
        var ps = new List<Npgsql.NpgsqlParameter>();
        if (cities != null)
        {
            ps.Add(new("fromCity", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = cities.FromCityKey });
            ps.Add(new("toCity", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = cities.ToCityKey });
        }
        else
        {
            ps.Add(new("fromLat", NpgsqlTypes.NpgsqlDbType.Double) { Value = fromLat });
            ps.Add(new("fromLng", NpgsqlTypes.NpgsqlDbType.Double) { Value = fromLng });
            ps.Add(new("toLat", NpgsqlTypes.NpgsqlDbType.Double) { Value = toLat });
            ps.Add(new("toLng", NpgsqlTypes.NpgsqlDbType.Double) { Value = toLng });
            ps.Add(new("radius", NpgsqlTypes.NpgsqlDbType.Double) { Value = TaxiLimits.MatchRadiusMeters });
        }
        ps.Add(new("category", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)category ?? DBNull.Value });
        if (day is { } d) ps.Add(RentNearBy.Infrastructure.Services.TaxiAvailabilitySql.Day(d));
        return ps;
    }

    public async Task<(IReadOnlyList<TaxiBrowseDto> Items, bool HasMore)> SearchByRoutePagedAsync(
        double fromLat, double fromLng, double toLat, double toLng, string? category, int page, int pageSize,
        DateOnly? day = null, bool cheapest = false, TaxiRouteCityPair? cities = null)
    {
        var ps = RouteParameters(fromLat, fromLng, toLat, toLng, category, day, cities);
        ps.Add(new Npgsql.NpgsqlParameter("offset", NpgsqlTypes.NpgsqlDbType.Integer) { Value = Math.Max(0, (page - 1) * pageSize) });
        ps.Add(new Npgsql.NpgsqlParameter("take", NpgsqlTypes.NpgsqlDbType.Integer) { Value = pageSize + 1 });
        var rows = await context.Database
            .SqlQueryRaw<SearchRow>(RouteSearchSql(day != null, cheapest, cities != null), ps.Cast<object>().ToArray())
            .ToListAsync();

        var hasMore = rows.Count > pageSize;
        var items = rows.Take(pageSize).Select(r => new TaxiBrowseDto
        {
            Id = r.Id,
            DriverName = r.DriverName,
            VehicleTypeName = r.VehicleTypeName,
            VehicleCategory = r.VehicleCategory,
            Seats = r.Seats,
            PlateDisplay = TaxiPlate.Format(r.NumberPlate),
            DisplayPhotoUrl = CloudinaryThumb.Apply(r.DisplayPhotoUrl, CloudinaryThumb.TaxiFace),
            CityName = r.CityName,
            DistrictName = r.DistrictName,
            MinFare = r.MinFare,
            RouteCount = (int)r.RouteCount,
            MatchedFare = r.MatchedFare,
            MatchedFromName = r.MatchedFromName,
            MatchedToName = r.MatchedToName,
            MatchedTripType = r.MatchedTripType,
            MatchReversed = r.MatchReversed,
            PriorityRank = r.PriorityRank,
            IsFeatured = r.IsFeatured,
            CreatedAt = r.CreatedAt,
        }).ToList();
        return (items, hasMore);
    }

    public async Task<int> CountRouteFreeAsync(
        double fromLat, double fromLng, double toLat, double toLng, string? category, DateOnly? day, IReadOnlyCollection<Guid> extraIds,
        TaxiRouteCityPair? cities = null)
    {
        var ps = RouteParameters(fromLat, fromLng, toLat, toLng, category, day, cities);
        ps.Add(new Npgsql.NpgsqlParameter("extra", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = extraIds.Distinct().ToArray() });
        var rows = await context.Database.SqlQueryRaw<int>(RouteFreeCountSql(day != null, cities != null), ps.Cast<object>().ToArray()).ToListAsync();
        return rows.Count == 0 ? 0 : rows[0];
    }

    public async Task<(IReadOnlyList<TaxiListing> Items, bool HasMore)> GetAdminPagedAsync(
        string status, int page, int pageSize)
    {
        var query = _dbSet
            .AsNoTracking()
            .Include(t => t.User)
            .Include(t => t.VehicleType)
            .Include(t => t.District)
            .Include(t => t.City)
            .Include(t => t.Routes.OrderBy(r => r.RouteIndex))
            .Where(t => !t.IsDeleted);
        if (status != "All")
            query = query.Where(t => t.Status == status);

        var items = await query
            .OrderByDescending(t => t.SubmittedAt != null)
            .ThenByDescending(t => t.SubmittedAt)
            .ThenByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize + 1)
            .ToListAsync();

        var hasMore = items.Count > pageSize;
        return (hasMore ? items.Take(pageSize).ToList().AsReadOnly() : items.AsReadOnly(), hasMore);
    }
}
