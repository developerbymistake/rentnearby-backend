using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Infrastructure.Services.People;

// Every list of people. Shared id pools (OutingFeedCache, the same for every viewer) + ONE per-viewer statement that
// re-checks PeopleSql.Discoverable. A person who is locked for the viewer is never read into a DTO: count only.
public sealed class PeopleReader(
    ApplicationDbContext db, IServiceScopeFactory scopes, OutingFeedCache cache, ITripCityCatalog catalog, PlusPlans plusPlans,
    TimeProvider clock) : IPeopleReader
{
    public async Task<IReadOnlyList<PersonCardDto>> RecommendedAsync(PeopleViewer viewer, CancellationToken ct = default)
    {
        var pool = await RecommendedPoolAsync(viewer.HomeStateName, ct);
        var today = Today();
        var rows = await db.Database.SqlQueryRaw<PersonRow>(PeopleSql.RecommendedSql,
            FriendDb.Uuid("me", viewer.UserId), FriendDb.Uuids("pool", pool.Ids), Ym(today), NullText("state", Blank(viewer.HomeStateName)),
            NullText("city", Blank(viewer.HomeCityName)), await plusPlans.ParameterAsync()).ToListAsync(ct);
        if (rows.Count < OutingLimits.RecommendedMin) return [];
        return rows.Select(r => FriendDb.PersonCard(r, today)).ToList();
    }

    public async Task<FriendExploreDto> ExploreAsync(PeopleViewer viewer, CancellationToken ct = default)
    {
        var pool = await RecommendedPoolAsync(viewer.HomeStateName, ct);
        if (pool.Ids.Count == 0) return new FriendExploreDto();
        var today = Today();
        var rows = await db.Database.SqlQueryRaw<PersonRow>(PeopleSql.ExploreSql,
            FriendDb.Uuid("me", viewer.UserId), FriendDb.Uuids("pool", pool.Ids), Ym(today), await plusPlans.ParameterAsync()).ToListAsync(ct);
        return ExploreAnswer(rows, viewer.Limits.PeopleSearch, today);
    }

    internal static FriendExploreDto ExploreAnswer(IReadOnlyList<IPersonColumns> rows, bool open, DateOnly today)
    {
        var visible = open ? rows.Count : Math.Min(rows.Count, OutingLimits.ExploreFreeVisible);
        return new FriendExploreDto
        {
            Items = rows.Take(visible).Select(r => FriendDb.PersonCard(r, today)).ToList(),
            LockedCount = rows.Count - visible,
        };
    }

    public async Task<NearPeopleDto> NearBlockAsync(PeopleViewer viewer, Guid districtId, CancellationToken ct = default)
    {
        var pool = await DistrictPoolAsync(districtId, ct);
        if (!viewer.Limits.NearMe)
            return new NearPeopleDto
            {
                State = NearPeopleStates.Locked,
                LockedCount = Math.Min(pool.Ids.Count(id => id != viewer.UserId), OutingLimits.PeopleNearLockedMax),
            };
        var open = new NearPeopleDto { State = NearPeopleStates.Open };
        if (pool.Ids.Count == 0) return open;
        var today = Today();
        var rows = await NearRowsAsync(viewer.UserId, districtId, pool.Ids, null, OutingLimits.RailMax + 1, today, ct);
        open.Items = rows.Take(OutingLimits.RailMax).Select(r => FriendDb.PersonCard(r, today)).ToList();
        open.More = rows.Count > OutingLimits.RailMax;
        return open;
    }

    public async Task<ExploreOutcome<PageDto<PersonCardDto>>> NearPageAsync(
        PeopleViewer viewer, Guid districtId, string? cursor, int limit, CancellationToken ct = default)
    {
        if (!viewer.Limits.NearMe) return ExploreOutcome<PageDto<PersonCardDto>>.Plus(PlusFeatures.NearMe, viewer.Limits);
        var depth = 1;
        NearAnchor? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryReadNearCursor(cursor, out var last, out depth) || depth < 2 || depth > OutingLimits.PeopleNearCachedPages)
                return ExploreOutcome<PageDto<PersonCardDto>>.Field("cursor");
            after = last;
        }
        var take = Math.Clamp(limit, 1, OutingLimits.PeopleNearPageMax);
        var pool = await DistrictPoolAsync(districtId, ct);
        var page = new PageDto<PersonCardDto>();
        if (pool.Ids.Count == 0) return ExploreOutcome<PageDto<PersonCardDto>>.Success(page);
        var today = Today();
        var rows = await NearRowsAsync(viewer.UserId, districtId, pool.Ids, after, take + 1, today, ct);
        var shown = rows.Take(take).ToList();
        page.Items = shown.Select(r => FriendDb.PersonCard(r, today)).ToList();
        if (rows.Count > take && depth < OutingLimits.PeopleNearCachedPages)
            {
            var last = shown[^1];
            page.NextCursor = NearCursor(new NearAnchor(last.LastActiveDate, last.DistrictAt ?? default, last.UserId), depth + 1);
        }
        return ExploreOutcome<PageDto<PersonCardDto>>.Success(page);
    }

    // The sort position a row HAD when its page was read. A later page continues from these values, so the person may
    // move in the order or leave the list between two pages.
    internal readonly record struct NearAnchor(DateOnly? Day, DateTime At, Guid UserId);

    private const char NearCursorJoin = '.';

    // Two signed parts of the one cursor helper, tied by the same id and depth: (area time, id) and (activity day, id).
    internal static string NearCursor(NearAnchor last, int depth)
        => KeysetCursor.Sign(last.At, last.UserId, depth) + NearCursorJoin
           + KeysetCursor.Sign(last.Day?.ToDateTime(TimeOnly.MinValue) ?? default, last.UserId, depth);

    internal static bool TryReadNearCursor(string cursor, out NearAnchor anchor, out int depth)
    {
        anchor = default;
        depth = 0;
        var cut = cursor.IndexOf(NearCursorJoin);
        if (cut <= 0 || cut != cursor.LastIndexOf(NearCursorJoin)) return false;
        if (!KeysetCursor.TryRead(cursor[..cut], out var at, out var id, out depth)) return false;
        if (!KeysetCursor.TryRead(cursor[(cut + 1)..], out var day, out var dayId, out var dayDepth)) return false;
        if (dayId != id || dayDepth != depth || day.Ticks % TimeSpan.TicksPerDay != 0) return false;
        anchor = new NearAnchor(day.Ticks == 0 ? null : DateOnly.FromDateTime(day), at, id);
        return true;
    }

    public async Task<ExploreOutcome<PeopleGoingDto>> GoingAsync(PeopleViewer viewer, PeopleGoingQuery query, CancellationToken ct = default)
    {
        var open = viewer.Limits.PeopleSearch;
        if (query.NeedsPeopleSearch && !open) return ExploreOutcome<PeopleGoingDto>.Plus(PlusFeatures.PeopleSearch, viewer.Limits);
        var byDistance = query.Sort == PeopleSorts.Distance;
        TripCityInfo? origin = null;
        IReadOnlyList<TripCityInfo> cities = [];
        if (byDistance)
        {
            if (viewer.EventCityKey is not { } home) return ExploreOutcome<PeopleGoingDto>.Field("sort");
            var snapshot = await catalog.GetAsync(ct);
            if (snapshot is null) return ExploreOutcome<PeopleGoingDto>.Fail(SocialErrorTypes.CityCatalogUnavailable);
            cities = snapshot.Cities;
            origin = cities.FirstOrDefault(c => c.CityKey == home);
            if (origin is null) return ExploreOutcome<PeopleGoingDto>.Field("sort");
        }

        var today = Today();
        var since = PeopleActiveFilters.Days(query.Active) is { } days ? today.AddDays(-days) : (DateOnly?)null;
        var gender = query.Gender switch
        {
            PeopleGenders.Male => SocialGenders.Male,
            PeopleGenders.Female => SocialGenders.Female,
            _ => null,
        };
        var take = open ? OutingLimits.PeoplePageMax + 1 : OutingLimits.PeopleFreeVisible;
        var rows = await db.Database.SqlQueryRaw<GoingRow>(PeopleSql.GoingSql,
            FriendDb.Uuid("me", viewer.UserId), new NpgsqlParameter("city", NpgsqlDbType.Bigint) { Value = query.CityKey },
            NullDate("from", query.From), NullDate("to", query.To), Ym(today),
            FriendDb.Bool("women", OutingGenderRule.CanJoin(JoinGenders.Women, viewer.Gender, viewer.UnderGenderReview)),
            FriendDb.Bool("men", OutingGenderRule.CanJoin(JoinGenders.Men, viewer.Gender, viewer.UnderGenderReview)),
            NullDate("since", since), NullText("gender", gender), NullInt("ageMin", query.AgeMin), NullInt("ageMax", query.AgeMax),
            FriendDb.Int("take", take), await plusPlans.ParameterAsync()).ToListAsync(ct);

        var total = rows.Count > 0 ? rows[0].Total : 0;
        IEnumerable<GoingRow> shown = rows.Take(open ? OutingLimits.PeoplePageMax : OutingLimits.PeopleFreeVisible);
        if (byDistance) shown = ByDistance(shown, origin!, cities);
        return ExploreOutcome<PeopleGoingDto>.Success(new PeopleGoingDto
        {
            Items = shown.Select(r => Going(r, today)).ToList(),
            LockedCount = open ? 0 : Math.Clamp(total - OutingLimits.PeopleFreeVisible, 0, OutingLimits.PeopleLockedShowMax),
            NextCursor = null,
        });
    }

    // City-level order only: the distance never leaves this method. People without a known event city come last.
    private static IEnumerable<GoingRow> ByDistance(IEnumerable<GoingRow> rows, TripCityInfo origin, IReadOnlyList<TripCityInfo> cities)
    {
        var list = rows.ToList();
        var wanted = list.Where(r => r.EventCityKey is not null).Select(r => r.EventCityKey!.Value).ToHashSet();
        var known = cities.Where(c => wanted.Contains(c.CityKey)).GroupBy(c => c.CityKey).ToDictionary(g => g.Key, g => g.First());
        double Km(GoingRow r) => r.EventCityKey is { } key && known.TryGetValue(key, out var city)
            ? key == origin.CityKey ? 0 : OutingFeedReader.DistanceKm(origin.Latitude, origin.Longitude, city.Latitude, city.Longitude)
            : double.MaxValue;
        return list.Select((r, i) => (Row: r, Km: Km(r), Index: i)).OrderBy(x => x.Km).ThenBy(x => x.Index).Select(x => x.Row);
    }

    private static PersonGoingDto Going(GoingRow r, DateOnly today)
    {
        var card = FriendDb.PersonCard<PersonGoingDto>(r, today);
        card.When = OutingFeedReader.When(new OutingFeedReader.OverlayRow
        {
            Kind = OutingKinds.Plan, DateMode = r.DateMode, StartDate = r.StartDate, EndDate = r.EndDate,
            WindowMonths = r.WindowMonths, WindowUntil = r.WindowUntil,
        });
        return card;
    }

    private async Task<List<NearRow>> NearRowsAsync(
        Guid me, Guid districtId, IReadOnlyList<Guid> ids, NearAnchor? after, int take, DateOnly today, CancellationToken ct)
        => await db.Database.SqlQueryRaw<NearRow>(PeopleSql.NearOverlaySql,
            FriendDb.Uuid("me", me), FriendDb.Uuids("ids", ids), FriendDb.Uuid("district", districtId),
            new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after?.UserId ?? DBNull.Value },
            NullDate("afterDay", after?.Day),
            new NpgsqlParameter("afterAt", NpgsqlDbType.TimestampTz) { Value = (object?)after?.At ?? DBNull.Value },
            Ym(today), FriendDb.Int("take", take), await plusPlans.ParameterAsync()).ToListAsync(ct);

    // The viewer's home state first, then everywhere: a state with one person (maybe the viewer) never empties the rail.
    // The statement itself ranks the home city and state first.
    private async Task<FeedIdPage> RecommendedPoolAsync(string? state, CancellationToken ct)
    {
        var all = await cache.GetAsync(OutingFeedKeys.PeoplePoolAll, true, _ => LoadPoolAsync(PeopleSql.AllPoolSql), ct,
            OutingFeedCache.PeoplePoolTtl, OutingFeedCache.PeoplePoolStaleTtl);
        if (await KnownStateAsync(state, ct) is not { } name || OutingFeedKeys.PeopleStateScope(name) is not { Length: > 2 } scope)
            return all;
        var own = await cache.GetAsync(OutingFeedKeys.PeoplePool(scope), true,
            _ => LoadPoolAsync(PeopleSql.StatePoolSql, FriendDb.Text("state", name)), ct,
            OutingFeedCache.PeoplePoolTtl, OutingFeedCache.PeoplePoolStaleTtl);
        return new FeedIdPage(own.Ids.Concat(all.Ids).Distinct().ToList(), null);
    }

    // Free profile text never names a shared pool: only a state of the live city catalog, as the catalog spells it.
    private async Task<string?> KnownStateAsync(string? state, CancellationToken ct)
    {
        if (Blank(state) is not { } name || await catalog.GetAsync(ct) is not { } snapshot) return null;
        return CatalogStates.GetValue(snapshot, StatesOf).TryGetValue(SearchKeys.Fold(name), out var canonical) ? canonical : null;
    }

    private static readonly ConditionalWeakTable<TripCityCatalogSnapshot, Dictionary<string, string>> CatalogStates = new();

    private static Dictionary<string, string> StatesOf(TripCityCatalogSnapshot snapshot)
    {
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var city in snapshot.Cities)
            if (!string.IsNullOrWhiteSpace(city.StateName)) states.TryAdd(SearchKeys.Fold(city.StateName), city.StateName);
        return states;
    }

    private Task<FeedIdPage> DistrictPoolAsync(Guid districtId, CancellationToken ct)
        => cache.GetAsync(OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleDistrictScope(districtId)), true,
            _ => LoadPoolAsync(PeopleSql.DistrictPoolSql, FriendDb.Uuid("district", districtId)), ct,
            OutingFeedCache.NearPoolTtl, OutingFeedCache.NearPoolStaleTtl);

    // Shared by every waiting viewer: its own context, never cancelled by the request that happened to start it.
    private async Task<FeedIdPage> LoadPoolAsync(string sql, params NpgsqlParameter[] ps)
    {
        await using var scope = scopes.CreateAsyncScope();
        var poolDb = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var today = Today();
        var ids = await poolDb.Database.SqlQueryRaw<Guid>(sql, [.. ps, Ym(today)]).ToListAsync(CancellationToken.None);
        return new FeedIdPage(ids, null);
    }

    private DateOnly Today() => IstTime.TodayIst(clock.GetUtcNow().UtcDateTime);

    private static NpgsqlParameter Ym(DateOnly today) => FriendDb.Int("ym", today.Year * 12 + today.Month);

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static NpgsqlParameter NullText(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter NullDate(string name, DateOnly? value) => new(name, NpgsqlDbType.Date) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter NullInt(string name, int? value) => new(name, NpgsqlDbType.Integer) { Value = (object?)value ?? DBNull.Value };

    // Flat row classes: an unmapped query type has no base type.
    private sealed class PersonRow : IPersonColumns
    {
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

    private sealed class NearRow : IPersonColumns
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
        public DateTime? DistrictAt { get; set; }
    }

    private sealed class GoingRow : IPersonColumns
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
        public string? DateMode { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public short? WindowMonths { get; set; }
        public DateOnly? WindowUntil { get; set; }
        public long? EventCityKey { get; set; }
        public int Total { get; set; }
    }
}
