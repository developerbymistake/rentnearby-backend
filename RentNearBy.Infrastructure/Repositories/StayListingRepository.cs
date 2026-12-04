using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.DTOs.Owner;
using RentNearBy.Core.Entities.Owner;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Owner.Be2;

namespace RentNearBy.Infrastructure.Repositories;

// Live to guests = Status Approved AND AcceptingGuests AND not deleted (literal in raw SQL so the
// planner can match the ix_staylistings_browse_* partial filters).
public class StayListingRepository(ApplicationDbContext context) : Repository<StayListing>(context), IStayListingRepository
{
    public async Task<StayListing?> GetLiveByUserAsync(Guid userId)
        => await _dbSet
            .Include(s => s.StayType)
            .Include(s => s.District)
            .Include(s => s.City)
            .Include(s => s.Rooms.OrderBy(r => r.RoomIndex))
            .Include(s => s.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery() // FB-30: rooms x photos would multiply the joined rows.
            .FirstOrDefaultAsync(s => s.UserId == userId && !s.IsDeleted);

    public async Task<StayListing?> GetLiveByUserReadAsync(Guid userId)
        => await _dbSet
            .AsNoTracking()
            .Include(s => s.StayType)
            .Include(s => s.District)
            .Include(s => s.City)
            .Include(s => s.Rooms.OrderBy(r => r.RoomIndex))
            .Include(s => s.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.UserId == userId && !s.IsDeleted);

    public async Task<string?> GetStatusByUserAsync(Guid userId)
        => await _dbSet
            .AsNoTracking()
            .Where(s => s.UserId == userId && !s.IsDeleted)
            .Select(s => s.Status)
            .FirstOrDefaultAsync();

    public async Task<bool> HasEverApprovedAsync(Guid userId)
        => await _dbSet.AnyAsync(s => s.UserId == userId && s.EverApproved);

    public async Task<bool> HasDeletedAsync(Guid userId)
        => await _dbSet.AnyAsync(x => x.UserId == userId && x.IsDeleted);

    // FB-33: one projected statement on IX_StayListings_UserId_IsDeleted instead of four.
    public async Task<OwnerListingFacts> GetOwnerFactsAsync(Guid userId)
        => OwnerListingFacts.Of(await _dbSet.AsNoTracking().Where(s => s.UserId == userId)
            .Select(s => new OwnerListingFacts.Row(s.Status, s.IsDeleted, s.SubmittedAt, s.EverApproved)).ToListAsync(), StayStatuses.Draft);

    public async Task<bool> HasSubmittedHistoryAsync(Guid userId)
        => await _dbSet.AnyAsync(s => s.UserId == userId
            && (s.Status != StayStatuses.Draft || s.SubmittedAt != null || s.EverApproved));

    // Row-locks every row of the user and bumps xmin, so a concurrent tracked write fails as a concurrency conflict.
    public async Task<int> TouchAllByUserAsync(Guid userId)
        => await _dbSet
            .Where(s => s.UserId == userId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.UpdatedAt, DateTime.UtcNow));

    public async Task<StayListing?> GetByIdWithAllAsync(Guid id)
        => await _dbSet
            .AsNoTracking()
            .Include(s => s.User)
            .Include(s => s.StayType)
            .Include(s => s.District)
            .Include(s => s.City)
            .Include(s => s.Rooms.OrderBy(r => r.RoomIndex))
            .Include(s => s.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == id && !s.IsDeleted);

    // Live only: the slug exists from the first step-1 save, so drafts, stays under review and
    // paused or suspended stays must not be reachable through it.
    public async Task<StayListing?> GetBySlugWithAllAsync(string slug)
        => await _dbSet
            .AsNoTracking()
            .Include(s => s.StayType)
            .Include(s => s.District)
            .Include(s => s.City)
            .Include(s => s.Rooms.OrderBy(r => r.RoomIndex))
            .Include(s => s.Photos.OrderBy(p => p.PhotoOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Slug == slug && !s.IsDeleted && s.Status == StayStatuses.Approved && s.AcceptingGuests);

    public async Task<StayListing?> GetByIdForAdminAsync(Guid id)
        => await _dbSet
            .AsNoTracking()
            .Include(s => s.User)
            .Include(s => s.StayType)
            .Include(s => s.District)
            .Include(s => s.City)
            .Include(s => s.Rooms.OrderBy(r => r.RoomIndex))
            .Include(s => s.Photos.OrderBy(p => p.PhotoOrder))
            .FirstOrDefaultAsync(s => s.Id == id);

    private sealed class BrowseRow
    {
        public StayBrowseDto Dto { get; set; } = null!;
        public int? Chip { get; set; }
    }

    // T3 (owner roles): the card chip is the percent of the live Lower rule that runs within the next 30 days (first start, then
    // the bigger percent), read in the same statement; the base FROM price never changes.
    private IQueryable<BrowseRow> ProjectBrowse(IQueryable<StayListing> query)
    {
        var today = IstTime.TodayIst(DateTime.UtcNow);
        var horizon = today.AddDays(OwnerLimits.StaysChipWithinDays);
        var rules = context.Set<StaySpecialPrice>();
        return query.Select(s => new BrowseRow
        {
            Dto = new StayBrowseDto
            {
                Id = s.Id,
                UserId = s.UserId,
                Name = s.Name,
                StayTypeId = s.StayTypeId,
                StayTypeName = s.StayType != null ? s.StayType.Name : null,
                ThumbnailUrl = s.Photos.OrderBy(p => p.PhotoOrder).Select(p => p.PhotoUrl).FirstOrDefault(),
                CityName = s.City != null ? s.City.Name : null,
                DistrictName = s.District != null ? s.District.Name : null,
                MinPricePerNight = s.MinPricePerNight,
                MealsChip = s.Rooms.Any(r => r.Meals == StayMeals.AllMeals) ? "All meals"
                    : s.Rooms.Any(r => r.Meals == StayMeals.Breakfast) ? "Breakfast"
                    : null,
                RoomNameChip = s.Rooms.OrderBy(r => r.PricePerNight).Select(r => r.RoomName).FirstOrDefault(),
                PriorityRank = s.PriorityRank,
                IsFeatured = s.IsFeatured,
                CreatedAt = s.CreatedAt,
            },
            Chip = rules
                .Where(r => r.StayListingId == s.Id && r.Direction == SpecialPriceDirections.Lower && !r.IsPaused && !r.PausedByPlan
                    && r.DateTo >= today && r.DateFrom <= horizon)
                .OrderBy(r => r.DateFrom).ThenByDescending(r => r.Percent)
                .Select(r => (int?)r.Percent)
                .FirstOrDefault(),
        });
    }

    private static List<StayBrowseDto> WithChips(List<BrowseRow> rows)
    {
        foreach (var r in rows)
        {
            r.Dto.PriceChip = PriceChipDto.Of(r.Chip);
            r.Dto.SetOffer(StayOfferFields.Undated(r.Dto.MinPricePerNight, r.Chip));
        }
        return rows.Select(r => r.Dto).ToList();
    }

    // District-free Home "Recently added", paid rank first (ix_staylistings_recent_active).
    public async Task<List<StayBrowseDto>> GetRecentProjectedAsync(int limit)
        => WithChips(await ProjectBrowse(_dbSet.AsNoTracking()
            .Where(s => s.Status == StayStatuses.Approved && s.AcceptingGuests && !s.IsDeleted)
            .OrderByDescending(s => s.PriorityRank)
            .ThenByDescending(s => s.CreatedAt)
            .Take(limit))
            .ToListAsync());

    public async Task<BrowsePage<StayBrowseDto>> BrowsePagedAsync(
        Guid districtId, Guid? cityId, string? meals, Guid? stayTypeId, string sortBy, int page, int pageSize, string? cursor)
    {
        page = Math.Clamp(page, 1, BrowseCursor.MaxPage);

        var query = _dbSet
            .AsNoTracking()
            .Where(s => s.Status == StayStatuses.Approved && s.AcceptingGuests && !s.IsDeleted
                && s.DistrictId == districtId);
        if (meals != null && StayMeals.All.Contains(meals))
            query = query.Where(s => s.Rooms.Any(r => r.Meals == meals));
        if (stayTypeId.HasValue)
            query = query.Where(s => s.StayTypeId == stayTypeId);

        if (sortBy is "price_asc" or "price_desc")
        {
            var cityFirst = query
                .OrderByDescending(s => s.PriorityRank)
                .ThenBy(s => cityId != null && s.CityId == cityId ? 0 : 1);
            var byPrice = sortBy == "price_asc"
                ? cityFirst.ThenBy(s => s.MinPricePerNight).ThenBy(s => s.Id)
                : cityFirst.ThenByDescending(s => s.MinPricePerNight).ThenByDescending(s => s.Id);
            var priced = WithChips(await ProjectBrowse(byPrice.Skip((page - 1) * pageSize).Take(pageSize + 1)).ToListAsync());
            return BrowseCursor.OffsetPage(priced, pageSize);
        }

        if (string.IsNullOrEmpty(cursor) && page > 1)
        {
            var offset = WithChips(await ProjectBrowse(query
                .OrderByDescending(s => s.PriorityRank)
                .ThenBy(s => cityId != null && s.CityId == cityId ? 0 : 1)
                .ThenByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize + 1))
                .ToListAsync());
            return BrowseCursor.OffsetPage(offset, pageSize);
        }

        // Keyset: phase walk over BrowseCursor v2.
        var ranks = await PlanCatalogCache.RanksForAsync(context, ListingKinds.Stay);
        var outsideRanks = BrowseCursor.OutsideRanks<StayListing>(s => s.PriorityRank, ranks);
        var phases = BrowseCursor.Phases(ranks, cityId.HasValue);
        var (start, afterAt, afterId) = BrowseCursor.Resume(cursor, phases);

        var items = new List<StayBrowseDto>(pageSize + 1);
        var itemPhases = new List<BrowsePhase>(pageSize + 1);
        for (var i = start; i < phases.Count; i++)
        {
            var phase = phases[i];
            var need = pageSize + 1 - items.Count;
            var rank = phase.Rank;
            var phaseQuery = rank == BrowseCursor.OtherRanks
                ? query.Where(outsideRanks)
                : query.Where(s => s.PriorityRank == rank);
            if (cityId.HasValue)
            {
                var cid = cityId.Value;
                phaseQuery = phase.CityOnly
                    ? phaseQuery.Where(s => s.CityId == cid)
                    : phaseQuery.Where(s => s.CityId == null || s.CityId != cid);
            }
            if (afterAt.HasValue)
            {
                var at = afterAt.Value;
                var aid = afterId;
                phaseQuery = phaseQuery.Where(s => s.CreatedAt <= at && (s.CreatedAt < at || s.Id.CompareTo(aid) < 0));
            }

            var rows = WithChips(await ProjectBrowse(phaseQuery
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Take(need))
                .ToListAsync());
            items.AddRange(rows);
            itemPhases.AddRange(Enumerable.Repeat(phase, rows.Count));
            afterAt = null;
            if (rows.Count == need) break;
        }

        return BrowseCursor.KeysetPage(items, itemPhases, pageSize, x => x.CreatedAt, x => x.Id);
    }

    private record BoxQueryResult(
        Guid Id, string? Name, Guid? StayTypeId, string? StayTypeName, int? MinPricePerNight, double Lat, double Lng,
        string? OwnerName, string? OwnerPhone, string? ThumbnailUrl, short PriorityRank, bool IsFeatured,
        int? MaxGuests, string? Meals, TimeOnly? CheckInTime, int RoomCount, string? RoomsJson, bool HasGroundFloorRoom,
        string? CityName, string? DistrictName, string? RulesJson, string? BlocksJson,
        int TripEnquiriesReceived, int TripEnquiriesAnsweredIn24h);

    private static string? CheckInText(TimeOnly? t) => t?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static (double MinLat, double MaxLat, double MinLng, double MaxLng)
        GetBoundingBox(double lat, double lng, double radiusKm)
    {
        const double R = 6371.0;
        var dLat = radiusKm / R * (180.0 / Math.PI);
        var dLng = radiusKm / (R * Math.Cos(lat * Math.PI / 180.0)) * (180.0 / Math.PI);
        return (lat - dLat, lat + dLat, lng - dLng, lng + dLng);
    }

    // Paging callers (city lists): keyset on (PriorityRank DESC, Id), the exact circle, no OFFSET.
    public Task<IEnumerable<StayNearbyDto>> GetNearbyAsync(
        double latitude, double longitude, double radiusKm, Guid? districtId, Guid? stayTypeId, int take, StayNearCursor? after = null)
    {
        if (take <= 0) throw new ArgumentOutOfRangeException(nameof(take), "take must be positive");
        return RunNearbyAsync(NearbySql(knn: false), latitude, longitude, radiusKm, districtId, stayTypeId, take, after);
    }

    // Map candidates of one cache cell: the cap nearest to the point (GiST KNN), never an unbounded fetch.
    public Task<IEnumerable<StayNearbyDto>> GetNearbyCandidatesAsync(
        double latitude, double longitude, double radiusKm, Guid? districtId, Guid? stayTypeId, int cap)
    {
        if (cap <= 0) throw new ArgumentOutOfRangeException(nameof(cap), "cap must be positive");
        return RunNearbyAsync(NearbySql(knn: true), latitude, longitude, radiusKm, districtId, stayTypeId, cap, null);
    }

    private const string NearbyFilterSql = """
                    WHERE s."Status" = 'Approved'
                      AND s."AcceptingGuests" = TRUE
                      AND s."IsDeleted" = FALSE
                      AND (@districtId::uuid IS NULL OR s."DistrictId" = @districtId::uuid)
                      AND (@stayTypeId::uuid IS NULL OR s."StayTypeId" = @stayTypeId::uuid)
                      AND s."Location" && ST_MakeEnvelope(@minLng::float8, @minLat::float8, @maxLng::float8, @maxLat::float8, 4326)::geography
                      AND ST_DWithin(s."Location", ST_SetSRID(ST_MakePoint(@lng::float8, @lat::float8), 4326)::geography,
                                     @radiusMeters::float8, false)
""";

    // FB-29: the page is chosen first (index columns only), then the four laterals run for the page rows only.
    public static string NearbySql(bool knn)
    {
        var page = knn
            ? NearbyFilterSql + """
                    ORDER BY s."Location" <-> ST_SetSRID(ST_MakePoint(@lng::float8, @lat::float8), 4326)::geography, s."Id"
                    LIMIT @limit::int4
"""
            : NearbyFilterSql + """
                      AND (@afterRank::int2 IS NULL OR s."PriorityRank" < @afterRank::int2
                           OR (s."PriorityRank" = @afterRank::int2 AND s."Id" > @afterId::uuid))
                    ORDER BY s."PriorityRank" DESC, s."Id"
                    LIMIT @limit::int4
""";
        return """
                WITH page AS (
                    SELECT s."Id", s."PriorityRank"
                    FROM "StayListings" s
""" + page + """
                )
""" + NearbyOuterSql;
    }

    private const string NearbyOuterSql = """
                SELECT
                    s."Id",
                    s."Name",
                    s."StayTypeId",
                    t."Name"       AS "StayTypeName",
                    s."MinPricePerNight",
                    s."Latitude"::float8   AS "Lat",
                    s."Longitude"::float8  AS "Lng",
                    u."Name"       AS "OwnerName",
                    CASE WHEN u."IsContactVisible" THEN u."PhoneNumber" END AS "OwnerPhone",
                    p."PhotoUrl"   AS "ThumbnailUrl",
                    s."PriorityRank",
                    s."IsFeatured",
                    rm."MaxGuests",
                    rm."Meals",
                    s."CheckInTime",
                    COALESCE(rm."RoomCount", 0) AS "RoomCount",
                    rm."RoomsJson",
                    COALESCE(rm."HasGroundFloorRoom", FALSE) AS "HasGroundFloorRoom",
                    c."Name" AS "CityName",
                    d."Name" AS "DistrictName",
                    sr."RulesJson",
                    sb."BlocksJson",
                    s."TripEnquiriesReceived",
                    s."TripEnquiriesAnsweredIn24h"
                FROM page pg
                JOIN "StayListings" s ON s."Id" = pg."Id"
                LEFT JOIN "Users" u ON u."Id" = s."UserId"
                LEFT JOIN "StayTypes" t ON t."Id" = s."StayTypeId"
                LEFT JOIN "Cities" c ON c."Id" = s."CityId"
                LEFT JOIN "Districts" d ON d."Id" = s."DistrictId"
                LEFT JOIN LATERAL (
                    SELECT p."PhotoUrl"
                    FROM "StayPhotos" p
                    WHERE p."StayListingId" = s."Id" AND NOT p."HiddenByPlan"
                    ORDER BY p."PhotoOrder"
                    LIMIT 1
                ) p ON TRUE
                LEFT JOIN LATERAL (
                    SELECT MAX(r."MaxGuests")::int4 AS "MaxGuests",
                           COUNT(*)::int4 AS "RoomCount",
                           string_agg(DISTINCT NULLIF(btrim(r."Meals"), ''), ' · ') AS "Meals",
                           json_agg(json_build_object('roomName', r."RoomName", 'maxGuests', r."MaxGuests", 'floor', r."Floor", 'pricePerNight', r."PricePerNight")
                                    ORDER BY r."RoomIndex")::text AS "RoomsJson",
                           bool_or(r."Floor" = 0) AS "HasGroundFloorRoom"
                    FROM "StayRooms" r
                    WHERE r."StayListingId" = s."Id" AND NOT r."HiddenByPlan"
                ) rm ON TRUE
                LEFT JOIN LATERAL (
                    SELECT json_agg(json_build_object('from', sp."DateFrom", 'to', sp."DateTo", 'lower', sp."Direction" = 'Lower', 'percent', sp."Percent")
                                    ORDER BY sp."DateFrom")::text AS "RulesJson"
                    FROM "StaySpecialPrices" sp
                    WHERE sp."StayListingId" = s."Id" AND sp."DateTo" >= @today AND NOT sp."IsPaused" AND NOT sp."PausedByPlan"
                ) sr ON TRUE
                LEFT JOIN LATERAL (
                    SELECT json_agg(json_build_object('from', sb."DateFrom", 'to', sb."DateTo") ORDER BY sb."DateFrom")::text AS "BlocksJson"
                    FROM "StayBlockedRanges" sb
                    WHERE sb."StayListingId" = s."Id" AND sb."DateTo" >= @today
                ) sb ON TRUE
                ORDER BY pg."PriorityRank" DESC, pg."Id"
""";

    private async Task<IEnumerable<StayNearbyDto>> RunNearbyAsync(
        string sql, double latitude, double longitude, double radiusKm, Guid? districtId, Guid? stayTypeId, int limit, StayNearCursor? after)
    {
        var (minLat, maxLat, minLng, maxLng) = GetBoundingBox(latitude, longitude, radiusKm);
        var today = IstTime.TodayIst(DateTime.UtcNow);
        object Db(object? v) => v ?? DBNull.Value;
        var ps = new object[]
        {
            new Npgsql.NpgsqlParameter("lat", latitude),
            new Npgsql.NpgsqlParameter("lng", longitude),
            new Npgsql.NpgsqlParameter("minLat", minLat),
            new Npgsql.NpgsqlParameter("maxLat", maxLat),
            new Npgsql.NpgsqlParameter("minLng", minLng),
            new Npgsql.NpgsqlParameter("maxLng", maxLng),
            new Npgsql.NpgsqlParameter("radiusMeters", radiusKm * 1000),
            new Npgsql.NpgsqlParameter("districtId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = Db(districtId) },
            new Npgsql.NpgsqlParameter("stayTypeId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = Db(stayTypeId) },
            new Npgsql.NpgsqlParameter("afterRank", NpgsqlTypes.NpgsqlDbType.Smallint) { Value = Db(after?.Rank) },
            new Npgsql.NpgsqlParameter("afterId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = Db(after?.Id) },
            new Npgsql.NpgsqlParameter("limit", limit),
            new Npgsql.NpgsqlParameter("today", NpgsqlTypes.NpgsqlDbType.Date) { Value = today },
        };
        var box = await context.Database.SqlQueryRaw<BoxQueryResult>(sql, ps).ToListAsync();

        if (box.Count == 0)
            return Enumerable.Empty<StayNearbyDto>();

        // The circle is applied in SQL (sphere), so every page row is kept: a paging caller sees exact page sizes.
        return box
            .Select(r => (Row: r, Dist: Haversine(latitude, longitude, r.Lat, r.Lng)))
            .OrderByDescending(x => x.Row.PriorityRank)
            .ThenBy(x => x.Dist)
            .Select(x => ToNearby(x.Row, x.Dist))
            .ToList();
    }

    private static StayNearbyDto ToNearby(BoxQueryResult r, double distanceKm) => new()
    {
        Id = r.Id,
        Name = r.Name,
        StayTypeId = r.StayTypeId,
        StayTypeName = r.StayTypeName,
        MinPricePerNight = r.MinPricePerNight,
        Latitude = (decimal)r.Lat,
        Longitude = (decimal)r.Lng,
        IsActive = true,
        OwnerName = r.OwnerName,
        OwnerPhone = r.OwnerPhone,
        ThumbnailUrl = r.ThumbnailUrl,
        DistanceKm = distanceKm,
        PriorityRank = r.PriorityRank,
        IsFeatured = r.IsFeatured,
        MaxGuests = r.MaxGuests,
        Meals = r.Meals,
        CheckInTime = CheckInText(r.CheckInTime),
        RoomCount = r.RoomCount,
        HasGroundFloorRoom = r.HasGroundFloorRoom,
        CityName = r.CityName,
        DistrictName = r.DistrictName,
        Rooms = StayNearbyRooms.Parse(r.RoomsJson),
        Rules = StayPriceFacts.ParseRules(r.RulesJson),
        Blocks = StayPriceFacts.ParseBlocks(r.BlocksJson),
        RepliesFast = StayReplyRules.RepliesFast(r.TripEnquiriesReceived, r.TripEnquiriesAnsweredIn24h) ? true : null,
    };

    // Keys of one View list page: the nearby circle, the order of StayBandRank computed in SQL, keyset (never OFFSET).
    public static string NearbyListKeySql(bool after) => """
                SELECT k."Id", k."PriorityRank", k."Band", k."Mm"
                FROM (
                    SELECT d."Id", d."PriorityRank", d."Mm", (d."Mm" / @bandMm::int8)::int4 AS "Band"
                    FROM (
                        SELECT s."Id", s."PriorityRank",
                               round(ST_Distance(s."Location", ST_SetSRID(ST_MakePoint(@lng::float8, @lat::float8), 4326)::geography,
                                                 false) * 1000)::int8 AS "Mm"
                        FROM "StayListings" s
""" + NearbyFilterSql + """
                    ) d
                ) k
""" + (after
        ? """
                WHERE (k."Band", -(k."PriorityRank"::int4), k."Mm", k."Id") > (@cBand::int4, -(@cRank::int4), @cMm::int8, @cId::uuid)
"""
        : string.Empty) + """
                ORDER BY k."Band", k."PriorityRank" DESC, k."Mm", k."Id"
                LIMIT @limit::int4
""";

    private const string NearbyByIdsSql = """
                WITH page AS (
                    SELECT s."Id", s."PriorityRank"
                    FROM "StayListings" s
                    WHERE s."Id" = ANY(@ids)
                )
""" + NearbyOuterSql;

    private sealed record ListKeyRow(Guid Id, short PriorityRank, int Band, long Mm);

    public async Task<IReadOnlyList<StayListRow>> GetNearbyListPageAsync(
        double latitude, double longitude, double radiusKm, Guid? districtId, Guid? stayTypeId, int take, StayListPosition? after)
    {
        if (take <= 0) throw new ArgumentOutOfRangeException(nameof(take), "take must be positive");
        var (minLat, maxLat, minLng, maxLng) = GetBoundingBox(latitude, longitude, radiusKm);
        var ps = new List<object>
        {
            new Npgsql.NpgsqlParameter("lat", latitude),
            new Npgsql.NpgsqlParameter("lng", longitude),
            new Npgsql.NpgsqlParameter("minLat", minLat),
            new Npgsql.NpgsqlParameter("maxLat", maxLat),
            new Npgsql.NpgsqlParameter("minLng", minLng),
            new Npgsql.NpgsqlParameter("maxLng", maxLng),
            new Npgsql.NpgsqlParameter("radiusMeters", radiusKm * 1000),
            new Npgsql.NpgsqlParameter("districtId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)districtId ?? DBNull.Value },
            new Npgsql.NpgsqlParameter("stayTypeId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stayTypeId ?? DBNull.Value },
            new Npgsql.NpgsqlParameter("bandMm", OwnerLimits.RankBandKm * 1_000_000L),
            new Npgsql.NpgsqlParameter("limit", take),
        };
        if (after != null)
        {
            ps.Add(new Npgsql.NpgsqlParameter("cBand", after.Band));
            ps.Add(new Npgsql.NpgsqlParameter("cRank", (int)after.Rank));
            ps.Add(new Npgsql.NpgsqlParameter("cMm", after.Millimetres));
            ps.Add(new Npgsql.NpgsqlParameter("cId", after.Id));
        }
        var keys = await context.Database.SqlQueryRaw<ListKeyRow>(NearbyListKeySql(after != null), ps.ToArray()).ToListAsync();
        if (keys.Count == 0) return [];

        var rows = await context.Database.SqlQueryRaw<BoxQueryResult>(NearbyByIdsSql,
            new Npgsql.NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
            {
                Value = keys.Select(k => k.Id).ToArray(),
            },
            new Npgsql.NpgsqlParameter("today", NpgsqlTypes.NpgsqlDbType.Date) { Value = IstTime.TodayIst(DateTime.UtcNow) })
            .ToListAsync();
        var byId = rows.ToDictionary(r => r.Id);
        return keys
            .Select(k => new StayListRow(
                byId.TryGetValue(k.Id, out var r) ? ToNearby(r, Haversine(latitude, longitude, r.Lat, r.Lng)) : null,
                new StayListPosition(k.Band, k.PriorityRank, k.Mm, k.Id)))
            .ToList();
    }

    private record KnnQueryResult(
        Guid Id, string? Name, Guid? StayTypeId, string? StayTypeName, int? MinPricePerNight, double Lat, double Lng,
        string? OwnerName, string? OwnerPhone, string? ThumbnailUrl, short PriorityRank, bool IsFeatured, double DistanceMeters,
        string? RoomsJson, bool HasGroundFloorRoom, string? CityName, string? DistrictName, string? RulesJson, string? BlocksJson,
        int TripEnquiriesReceived, int TripEnquiriesAnsweredIn24h);

    public async Task<IEnumerable<StayNearbyDto>> GetNearestAsync(
        double latitude, double longitude, int count, Guid? districtId, Guid? stayTypeId, double? maxKm = null)
    {
        double? maxMeters = maxKm is { } km ? km * 1000 : null;
        var today = IstTime.TodayIst(DateTime.UtcNow);
        // <-> is KNN-index-assisted by ix_staylistings_location_gist; the n rows are re-sorted paid rank first.
        var rows = await context.Database
            .SqlQuery<KnnQueryResult>($"""
                SELECT
                    s."Id",
                    s."Name",
                    s."StayTypeId",
                    t."Name"       AS "StayTypeName",
                    s."MinPricePerNight",
                    s."Latitude"::float8   AS "Lat",
                    s."Longitude"::float8  AS "Lng",
                    u."Name"       AS "OwnerName",
                    CASE WHEN u."IsContactVisible" THEN u."PhoneNumber" END AS "OwnerPhone",
                    p."PhotoUrl"   AS "ThumbnailUrl",
                    s."PriorityRank",
                    s."IsFeatured",
                    ST_Distance(s."Location", ST_MakePoint({longitude}, {latitude})::geography) AS "DistanceMeters",
                    rm."RoomsJson",
                    COALESCE(rm."HasGroundFloorRoom", FALSE) AS "HasGroundFloorRoom",
                    c."Name" AS "CityName",
                    d."Name" AS "DistrictName",
                    sr."RulesJson",
                    sb."BlocksJson",
                    s."TripEnquiriesReceived",
                    s."TripEnquiriesAnsweredIn24h"
                FROM "StayListings" s
                LEFT JOIN "Users" u ON u."Id" = s."UserId"
                LEFT JOIN "StayTypes" t ON t."Id" = s."StayTypeId"
                LEFT JOIN "Cities" c ON c."Id" = s."CityId"
                LEFT JOIN "Districts" d ON d."Id" = s."DistrictId"
                LEFT JOIN LATERAL (
                    SELECT p."PhotoUrl"
                    FROM "StayPhotos" p
                    WHERE p."StayListingId" = s."Id" AND NOT p."HiddenByPlan"
                    ORDER BY p."PhotoOrder"
                    LIMIT 1
                ) p ON TRUE
                LEFT JOIN LATERAL (
                    SELECT json_agg(json_build_object('roomName', r."RoomName", 'maxGuests', r."MaxGuests", 'floor', r."Floor", 'pricePerNight', r."PricePerNight")
                                    ORDER BY r."RoomIndex")::text AS "RoomsJson",
                           bool_or(r."Floor" = 0) AS "HasGroundFloorRoom"
                    FROM "StayRooms" r
                    WHERE r."StayListingId" = s."Id" AND NOT r."HiddenByPlan"
                ) rm ON TRUE
                LEFT JOIN LATERAL (
                    SELECT json_agg(json_build_object('from', sp."DateFrom", 'to', sp."DateTo", 'lower', sp."Direction" = 'Lower', 'percent', sp."Percent")
                                    ORDER BY sp."DateFrom")::text AS "RulesJson"
                    FROM "StaySpecialPrices" sp
                    WHERE sp."StayListingId" = s."Id" AND sp."DateTo" >= {today} AND NOT sp."IsPaused" AND NOT sp."PausedByPlan"
                ) sr ON TRUE
                LEFT JOIN LATERAL (
                    SELECT json_agg(json_build_object('from', sb."DateFrom", 'to', sb."DateTo") ORDER BY sb."DateFrom")::text AS "BlocksJson"
                    FROM "StayBlockedRanges" sb
                    WHERE sb."StayListingId" = s."Id" AND sb."DateTo" >= {today}
                ) sb ON TRUE
                WHERE s."Status" = 'Approved'
                  AND s."AcceptingGuests" = TRUE
                  AND s."IsDeleted" = FALSE
                  AND s."Location" IS NOT NULL
                  AND ({districtId}::uuid IS NULL OR s."DistrictId" = {districtId}::uuid)
                  AND ({maxMeters}::float8 IS NULL OR ST_DWithin(s."Location", ST_MakePoint({longitude}, {latitude})::geography, {maxMeters}::float8))
                  AND ({stayTypeId}::uuid IS NULL OR s."StayTypeId" = {stayTypeId}::uuid)
                ORDER BY s."Location" <-> ST_MakePoint({longitude}, {latitude})::geography
                LIMIT {count}
                """)
            .ToListAsync();

        return rows
            .OrderByDescending(r => r.PriorityRank)
            .ThenBy(r => r.DistanceMeters)
            .Select(r => new StayNearbyDto
            {
                Id = r.Id,
                Name = r.Name,
                StayTypeId = r.StayTypeId,
                StayTypeName = r.StayTypeName,
                MinPricePerNight = r.MinPricePerNight,
                Latitude = (decimal)r.Lat,
                Longitude = (decimal)r.Lng,
                IsActive = true,
                OwnerName = r.OwnerName,
                OwnerPhone = r.OwnerPhone,
                ThumbnailUrl = r.ThumbnailUrl,
                DistanceKm = r.DistanceMeters / 1000.0,
                PriorityRank = r.PriorityRank,
                IsFeatured = r.IsFeatured,
                HasGroundFloorRoom = r.HasGroundFloorRoom,
                CityName = r.CityName,
                DistrictName = r.DistrictName,
                Rooms = StayNearbyRooms.Parse(r.RoomsJson),
                Rules = StayPriceFacts.ParseRules(r.RulesJson),
                Blocks = StayPriceFacts.ParseBlocks(r.BlocksJson),
                RepliesFast = StayReplyRules.RepliesFast(r.TripEnquiriesReceived, r.TripEnquiriesAnsweredIn24h) ? true : null,
            })
            .ToList();
    }

    public async Task<(IReadOnlyList<StayListing> Items, bool HasMore)> GetAdminPagedAsync(
        string status, int page, int pageSize)
    {
        var take = pageSize + 1;
        var items = await _dbSet
            .AsNoTracking()
            .Include(s => s.User)
            .Include(s => s.StayType)
            .Include(s => s.District)
            .Include(s => s.City)
            .Include(s => s.Rooms.OrderBy(r => r.RoomIndex))
            .Where(s => !s.IsDeleted && s.Status == status)
            .OrderByDescending(s => s.SubmittedAt)
            .ThenByDescending(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(take)
            .ToListAsync();

        var hasMore = items.Count > pageSize;
        return (hasMore ? items.Take(pageSize).ToList().AsReadOnly() : items.AsReadOnly(), hasMore);
    }

    private static double Haversine(double lat1, double lng1, double lat2, double lng2)
    {
        const double R = 6371;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLng = (lng2 - lng1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
              + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180)
              * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }
}
