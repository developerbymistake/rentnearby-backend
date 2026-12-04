using System.Collections;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Paging;

namespace RentNearBy.Infrastructure.Services.People;

// Every list of people. Shared id pools (OutingFeedCache, the same for every viewer) or ranked lists (RankedListCache) + a
// per-viewer statement that re-checks PeopleSql.Discoverable. A person who is locked for the viewer is never read into a
// DTO: count only. Paged lists: ListPaging, 20 per page, no total cap.
public sealed class PeopleReader(
    ApplicationDbContext db, IServiceScopeFactory scopes, OutingFeedCache cache, RankedListCache ranked, ITripCityCatalog catalog,
    PlusPlans plusPlans, TimeProvider clock, ILogger<PeopleReader> logger) : IPeopleReader
{
    // Card statements of one page: rows dropped by the re-check are refilled from the ranked list, then the page is short.
    internal const int CardReads = 3;
    private const int NearBlockSize = OutingLimits.RailMax + 1;
    private const string ExploreScope = "explore";

    private static readonly TimeSpan GoingTtl = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan GoingFirstPageAge = TimeSpan.FromSeconds(10);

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
        => (await ExplorePageAsync(viewer, null, ct)).Value!;

    public async Task<ExploreOutcome<FriendExploreDto>> ExplorePageAsync(
        PeopleViewer viewer, string? cursor, CancellationToken ct = default)
    {
        if (!viewer.Limits.PeopleSearch)
        {
            if (!string.IsNullOrEmpty(cursor))
                return ExploreOutcome<FriendExploreDto>.Plus(PlusFeatures.PeopleSearch, viewer.Limits);
            return ExploreOutcome<FriendExploreDto>.Success(await LockedExploreAsync(viewer, ct));
        }
        if (!ListPaging.TryParse(cursor, ExploreScope, out var after)) return ExploreOutcome<FriendExploreDto>.Field("cursor");

        var today = Today();
        var ps = new List<object>
        {
            FriendDb.Uuid("me", viewer.UserId), Ym(today), FriendDb.Int("take", ListPaging.PageSize + 1), await plusPlans.ParameterAsync(),
        };
        if (after is not null)
        {
            ps.Add(NullDate("day", DateOnly.FromDayNumber((int)after.Major)));
            ps.Add(FriendDb.Uuid("id", after.Id));
        }
        var rows = await db.Database
            .SqlQueryRaw<PersonRow>(after is null ? PeopleSql.ExploreFirstSql : PeopleSql.ExploreAfterSql, ps.ToArray())
            .ToListAsync(ct);
        var page = ListPaging.FromQuery(rows, ListPaging.PageSize, after, ExploreScope,
            r => (Day(r.LastActiveDate), 0L, r.UserId), r => FriendDb.PersonCard(r, today));
        return ExploreOutcome<FriendExploreDto>.Success(new FriendExploreDto { Items = page.Items, NextCursor = page.NextCursor });
    }

    // The free rail: the shared pool, at most RailMax rows, never a cursor.
    private async Task<FriendExploreDto> LockedExploreAsync(PeopleViewer viewer, CancellationToken ct)
    {
        var pool = await RecommendedPoolAsync(viewer.HomeStateName, ct);
        if (pool.Ids.Count == 0) return new FriendExploreDto();
        var today = Today();
        var rows = await db.Database.SqlQueryRaw<PersonRow>(PeopleSql.ExploreSql,
            FriendDb.Uuid("me", viewer.UserId), FriendDb.Uuids("pool", pool.Ids), Ym(today), await plusPlans.ParameterAsync()).ToListAsync(ct);
        return ExploreAnswer(rows, false, today);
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
        var state = viewer.Limits.NearMe ? NearPeopleStates.Open : NearPeopleStates.Locked;
        // A locked viewer only gets a capped count: it never builds the district's ranked list.
        if (!viewer.Limits.NearMe)
            return new NearPeopleDto { State = state, LockedCount = await NearLockedCountAsync(viewer.UserId, districtId, ct) };
        IReadOnlyList<NearRank> list;
        try
        {
            list = Without(await NearRankedAsync(districtId, ct), viewer.UserId);
        }
        catch (FeedBusyException)
        {
            // The block is one part of What's Happening: a busy build empties the block, never the whole answer.
            logger.LogWarning("people.near.busy {District}", districtId);
            return new NearPeopleDto { State = state };
        }
        var open = new NearPeopleDto { State = state };
        if (list.Count == 0) return open;
        var today = Today();
        var window = list.Take(NearBlockSize * CardReads).ToList();
        var (cards, used) = await FillAsync(window, NearBlockSize, r => r.UserId,
            ids => NearCardsAsync(viewer.UserId, districtId, ids, today, ct));
        open.Items = cards.Take(OutingLimits.RailMax).Select(r => FriendDb.PersonCard(r, today)).ToList();
        open.More = cards.Count > OutingLimits.RailMax || used < list.Count;
        return open;
    }

    // From the cached district list when there is one, else one statement that stops at the cap.
    private async Task<int> NearLockedCountAsync(Guid me, Guid districtId, CancellationToken ct)
    {
        if (ranked.TryPeek<NearRank>(NearScope(districtId), OutingFeedCache.NearPoolTtl, out var held))
            return Math.Min(Without(held, me).Count, OutingLimits.PeopleNearLockedMax);
        var rows = await db.Database.SqlQueryRaw<Guid>(PeopleSql.NearLockedSql,
            FriendDb.Uuid("me", me), FriendDb.Uuid("district", districtId), Ym(Today()),
            FriendDb.Int("take", OutingLimits.PeopleNearLockedMax)).ToListAsync(ct);
        return rows.Count;
    }

    public async Task<ExploreOutcome<PageDto<PersonCardDto>>> NearPageAsync(
        PeopleViewer viewer, Guid districtId, string? cursor, int limit, CancellationToken ct = default)
    {
        if (!viewer.Limits.NearMe) return ExploreOutcome<PageDto<PersonCardDto>>.Plus(PlusFeatures.NearMe, viewer.Limits);
        var scope = NearScope(districtId);
        if (!ListPaging.TryParse(cursor, scope, out var after)) return ExploreOutcome<PageDto<PersonCardDto>>.Field("cursor");
        var size = ListPaging.Size(limit);
        var list = Without(await NearRankedAsync(districtId, ct), viewer.UserId);
        var today = Today();
        var window = ListPaging.ByKey(list, size * CardReads, after, scope, NearKeyOf, NearIsAfter).Items;
        var (cards, used) = await FillAsync(window, size, r => r.UserId,
            ids => NearCardsAsync(viewer.UserId, districtId, ids, today, ct));
        return ExploreOutcome<PageDto<PersonCardDto>>.Success(new PageDto<PersonCardDto>
        {
            Items = cards.Select(r => FriendDb.PersonCard(r, today)).ToList(),
            NextCursor = used == 0 ? null : ListPaging.ByKey(list, used, after, scope, NearKeyOf, NearIsAfter).NextCursor,
        });
    }

    public async Task<ExploreOutcome<PeopleGoingDto>> GoingAsync(PeopleViewer viewer, PeopleGoingQuery query, CancellationToken ct = default)
    {
        var open = viewer.Limits.PeopleSearch;
        if (!open && (query.NeedsPeopleSearch || !string.IsNullOrEmpty(query.Cursor)))
            return ExploreOutcome<PeopleGoingDto>.Plus(PlusFeatures.PeopleSearch, viewer.Limits);
        var today = Today();
        if (!open) return ExploreOutcome<PeopleGoingDto>.Success(await LockedGoingAsync(viewer, query, today, ct));

        var byDistance = query.Sort == PeopleSorts.Distance;
        if (byDistance && viewer.EventCityKey is null) return ExploreOutcome<PeopleGoingDto>.Field("sort");
        var scope = GoingScope(query, byDistance ? viewer.EventCityKey : null);
        if (!ListPaging.TryParse(query.Cursor, scope, out var after)) return ExploreOutcome<PeopleGoingDto>.Field("cursor");

        TripCityInfo? origin = null;
        IReadOnlyList<TripCityInfo> cities = [];
        if (byDistance)
        {
            var snapshot = await catalog.GetAsync(ct);
            if (snapshot is null) return ExploreOutcome<PeopleGoingDto>.Fail(SocialErrorTypes.CityCatalogUnavailable);
            cities = snapshot.Cities;
            origin = cities.FirstOrDefault(c => c.CityKey == viewer.EventCityKey);
            if (origin is null) return ExploreOutcome<PeopleGoingDto>.Field("sort");
        }

        var list = await GoingRankedAsync(viewer, query, scope, origin, cities, after is null ? GoingFirstPageAge : GoingTtl, today, ct);
        // Distance has no key that may leave the server: its cursor is (index, id).
        var window = byDistance
            ? ListPaging.ByAnchor(list, ListPaging.PageSize * CardReads, after, scope, r => r.UserId).Items
            : ListPaging.ByKey(list, ListPaging.PageSize * CardReads, after, scope, ActiveKeyOf, ActiveIsAfter).Items;
        var (cards, used) = await FillAsync(window, ListPaging.PageSize, r => r.UserId,
            ids => GoingCardsAsync(viewer, query, ids, today, ct));
        var next = used == 0
            ? null
            : byDistance
                ? ListPaging.ByAnchor(list, used, after, scope, r => r.UserId).NextCursor
                : ListPaging.ByKey(list, used, after, scope, ActiveKeyOf, ActiveIsAfter).NextCursor;
        return ExploreOutcome<PeopleGoingDto>.Success(new PeopleGoingDto
        {
            Items = cards.Select(r => GoingCardOf(r, today)).ToList(),
            NextCursor = next,
        });
    }

    // The locked viewer: ONE bounded statement, the first people open, the rest only counted (capped).
    private async Task<PeopleGoingDto> LockedGoingAsync(PeopleViewer viewer, PeopleGoingQuery query, DateOnly today, CancellationToken ct)
    {
        object[] ps =
        [
            .. GoingParameters(viewer.UserId, query, Women(viewer), Men(viewer), today),
            FriendDb.Int("take", OutingLimits.PeopleFreeVisible + OutingLimits.PeopleLockedShowMax),
            await plusPlans.ParameterAsync(),
        ];
        var rows = await db.Database.SqlQueryRaw<GoingRow>(PeopleSql.GoingSql, ps).ToListAsync(ct);
        return new PeopleGoingDto
        {
            Items = rows.Take(OutingLimits.PeopleFreeVisible).Select(r => GoingCardOf(r, today)).ToList(),
            LockedCount = Math.Clamp(rows.Count - OutingLimits.PeopleFreeVisible, 0, OutingLimits.PeopleLockedShowMax),
        };
    }

    // Everybody going, in the final order of the sort, for one viewer and query. The build outlives the request: it takes
    // plain values only and its own context.
    private Task<IReadOnlyList<GoingRank>> GoingRankedAsync(
        PeopleViewer viewer, PeopleGoingQuery query, string scope, TripCityInfo? origin, IReadOnlyList<TripCityInfo> cities,
        TimeSpan maxAge, DateOnly today, CancellationToken ct)
    {
        var me = viewer.UserId;
        var women = Women(viewer);
        var men = Men(viewer);
        var key = string.Join(':', "going", me.ToString("N"), women, men, today.DayNumber, scope);
        return ranked.GetAsync(key, GoingTtl, maxAge, async (services, token) =>
        {
            var rows = await services.GetRequiredService<ApplicationDbContext>().Database
                .SqlQueryRaw<GoingRank>(PeopleSql.GoingRankSql, GoingParameters(me, query, women, men, today))
                .ToListAsync(token);
            return origin is null ? rows : ByDistance(rows, origin, cities);
        }, ct, RankedBuild.Going);
    }

    private static object[] GoingParameters(Guid me, PeopleGoingQuery query, bool women, bool men, DateOnly today)
    {
        var since = PeopleActiveFilters.Days(query.Active) is { } days ? today.AddDays(-days) : (DateOnly?)null;
        var gender = query.Gender switch
        {
            PeopleGenders.Male => SocialGenders.Male,
            PeopleGenders.Female => SocialGenders.Female,
            _ => null,
        };
        return
        [
            FriendDb.Uuid("me", me), new NpgsqlParameter("city", NpgsqlDbType.Bigint) { Value = query.CityKey },
            NullDate("from", query.From), NullDate("to", query.To), Ym(today),
            FriendDb.Bool("women", women), FriendDb.Bool("men", men),
            NullDate("since", since), NullText("gender", gender), NullInt("ageMin", query.AgeMin), NullInt("ageMax", query.AgeMax),
        ];
    }

    private static bool Women(PeopleViewer v) => OutingGenderRule.CanJoin(JoinGenders.Women, v.Gender, v.UnderGenderReview);

    private static bool Men(PeopleViewer v) => OutingGenderRule.CanJoin(JoinGenders.Men, v.Gender, v.UnderGenderReview);

    // Everything that changes the order or the membership of a going list. eventCity = the viewer's, for distance only.
    internal static string GoingScope(PeopleGoingQuery query, long? eventCity)
        => string.Join(':', "going", query.CityKey, query.From?.DayNumber, query.To?.DayNumber, query.Sort, query.Active,
            query.Gender, query.AgeMin, query.AgeMax, eventCity);

    internal static string NearScope(Guid districtId) => string.Concat("near:", districtId.ToString("N"));

    // One list per district, the same for every viewer.
    internal Task<IReadOnlyList<NearRank>> NearRankedAsync(Guid districtId, CancellationToken ct)
    {
        var today = Today();
        return ranked.GetAsync(NearScope(districtId), OutingFeedCache.NearPoolTtl, OutingFeedCache.NearPoolTtl,
            (services, token) => services.GetRequiredService<ApplicationDbContext>().Database
                .SqlQueryRaw<NearRank>(PeopleSql.DistrictRankSql, FriendDb.Uuid("district", districtId), Ym(today))
                .ToListAsync(token), ct);
    }

    // Active sort: activity day descending (never active = 0, last), then id.
    internal static (long Major, long Minor, Guid Id) ActiveKeyOf(GoingRank r) => (Day(r.LastActiveDate), 0, r.UserId);

    internal static bool ActiveIsAfter(GoingRank r, ListPaging.Position after)
    {
        var day = Day(r.LastActiveDate);
        return day != after.Major ? day < after.Major : TripExpenseEngine.CompareIds(r.UserId, after.Id) > 0;
    }

    // People near: activity day descending, then the newest area report, then id.
    internal static (long Major, long Minor, Guid Id) NearKeyOf(NearRank r) => (Day(r.LastActiveDate), r.LastDistrictAt.Ticks, r.UserId);

    internal static bool NearIsAfter(NearRank r, ListPaging.Position after)
    {
        var day = Day(r.LastActiveDate);
        if (day != after.Major) return day < after.Major;
        var at = r.LastDistrictAt.Ticks;
        return at != after.Minor ? at < after.Minor : TripExpenseEngine.CompareIds(r.UserId, after.Id) > 0;
    }

    private static long Day(DateOnly? day) => day?.DayNumber ?? 0;

    // Cards of a window of a ranked list, in its order: at most CardReads statements of up to size ids each. Used = the rows
    // of the window consumed (shown, or dropped by the re-check), which is where the next page starts.
    internal static async Task<(List<TCard> Cards, int Used)> FillAsync<TRank, TCard>(
        IReadOnlyList<TRank> window, int size, Func<TRank, Guid> id, Func<Guid[], Task<Dictionary<Guid, TCard>>> read)
    {
        var cards = new List<TCard>(size);
        var used = 0;
        for (var round = 0; round < CardReads && used < window.Count && cards.Count < size; round++) // batch-loop
        {
            var ids = window.Skip(used).Take(size).Select(id).ToArray();
            var found = await read(ids); // batch-loop
            for (var i = 0; i < ids.Length && cards.Count < size; i++, used++)
                if (found.TryGetValue(ids[i], out var card)) cards.Add(card);
        }
        return (cards, used);
    }

    private async Task<Dictionary<Guid, PersonRow>> NearCardsAsync(
        Guid me, Guid districtId, Guid[] ids, DateOnly today, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<PersonRow>(PeopleSql.NearOverlaySql,
                FriendDb.Uuid("me", me), FriendDb.Uuids("ids", ids), FriendDb.Uuid("district", districtId), Ym(today),
                await plusPlans.ParameterAsync()).ToListAsync(ct))
            .ToDictionary(r => r.UserId);

    private async Task<Dictionary<Guid, GoingRow>> GoingCardsAsync(
        PeopleViewer viewer, PeopleGoingQuery query, Guid[] ids, DateOnly today, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<GoingRow>(PeopleSql.GoingCardSql,
                FriendDb.Uuid("me", viewer.UserId), FriendDb.Uuids("ids", ids),
                new NpgsqlParameter("city", NpgsqlDbType.Bigint) { Value = query.CityKey },
                NullDate("from", query.From), NullDate("to", query.To), Ym(today),
                FriendDb.Bool("women", Women(viewer)), FriendDb.Bool("men", Men(viewer)),
                await plusPlans.ParameterAsync()).ToListAsync(ct))
            .ToDictionary(r => r.UserId);

    // The ranked list without the viewer, as a view: a long list is not copied for every request.
    private static IReadOnlyList<NearRank> Without(IReadOnlyList<NearRank> list, Guid me)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i].UserId == me) return new SkipOne<NearRank>(list, i);
        return list;
    }

    private sealed class SkipOne<T>(IReadOnlyList<T> source, int skipped) : IReadOnlyList<T>
    {
        public int Count => source.Count - 1;

        public T this[int index] => source[index < skipped ? index : index + 1];

        public IEnumerator<T> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // City-level order only: the distance never leaves this method. People without a known event city come last; inside one
    // distance the activity order of the statement is kept.
    internal static List<GoingRank> ByDistance(List<GoingRank> rows, TripCityInfo origin, IReadOnlyList<TripCityInfo> cities)
    {
        var wanted = rows.Where(r => r.EventCityKey is not null).Select(r => r.EventCityKey!.Value).ToHashSet();
        var km = cities.Where(c => wanted.Contains(c.CityKey)).GroupBy(c => c.CityKey).ToDictionary(g => g.Key,
            g => g.Key == origin.CityKey
                ? 0d
                : OutingFeedReader.DistanceKm(origin.Latitude, origin.Longitude, g.First().Latitude, g.First().Longitude));
        return rows.OrderBy(r => r.EventCityKey is { } key && km.TryGetValue(key, out var d) ? d : double.MaxValue).ToList();
    }

    private static PersonGoingDto GoingCardOf(GoingRow r, DateOnly today)
    {
        var card = FriendDb.PersonCard<PersonGoingDto>(r, today);
        card.When = When(r.DateMode, r.StartDate, r.EndDate, r.WindowMonths, r.WindowUntil);
        return card;
    }

    private static OutingWhenDto When(string? mode, DateOnly? start, DateOnly? end, short? months, DateOnly? until)
        => OutingFeedReader.When(new OutingFeedReader.OverlayRow
        {
            Kind = OutingKinds.Plan, DateMode = mode, StartDate = start, EndDate = end, WindowMonths = months, WindowUntil = until,
        });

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

    // One row of a district's ranked list (cached).
    internal sealed class NearRank
    {
        public Guid UserId { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public DateTime LastDistrictAt { get; set; }
    }

    // One row of a ranked going list (cached): only what orders the person; never a date or a distance.
    internal sealed class GoingRank
    {
        public Guid UserId { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public long? EventCityKey { get; set; }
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
    }
}
