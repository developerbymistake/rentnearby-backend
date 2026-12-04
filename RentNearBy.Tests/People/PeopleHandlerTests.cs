using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Outings.Edge;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.People;

// Limits of a seeker with chosen switches (IsPlus is deliberately independent of them: a gate reads the switch).
public static class PeopleLimits
{
    public static SeekerLimits Of(bool nearMe = false, bool travelMode = false, bool peopleSearch = false, bool isPlus = false,
        bool canUpgrade = true, string planState = OwnerPlanCardStates.Free) => new(
        IsPlus: isPlus, CanUpgrade: canUpgrade, Plans: 2, Events: 2, FriendRequestsPerDay: 3, OpenJoinRequests: 3, NewChatsPerDay: 3,
        GenderOnlyTrips: false, NearMe: nearMe, TravelMode: travelMode, ProfileViews: false, GroupChat: false, PeopleSearch: peopleSearch,
        PlanState: planState, EndsAt: null, FreePlans: 2, PaidPlans: 6, FreeEvents: 2, PaidEvents: 6);

    public static readonly SeekerLimits Free = Of();
    public static readonly SeekerLimits AllOn = Of(nearMe: true, travelMode: true, peopleSearch: true);

    public static PeopleViewer Viewer(Guid id, SeekerLimits limits, string? gender = SocialGenders.Male, bool underReview = false,
        long? eventCity = null, string? state = null, string? city = null)
        => new(id, gender, underReview, eventCity, state, city, limits);
}

// GET /trips/people?... : the first invalid member names its field.
public class PeopleParseTests
{
    private static readonly DateOnly Today = new(2026, 12, 2);

    private static TripPeopleHandlers.ParsedGoing Parse(long? cityKey = 210000001, string? from = null, string? to = null, string? sort = null,
        string? active = null, string? gender = null, int? ageMin = null, int? ageMax = null)
        => TripPeopleHandlers.ParseGoing(cityKey, from, to, sort, active, gender, ageMin, ageMax, Today);

    [Fact]
    public void A_city_alone_is_the_free_query()
    {
        var q = Parse().Query!;
        Assert.Equal(new PeopleGoingQuery(210000001, null, null, PeopleSorts.Active, null, null, null, null), q);
        Assert.False(q.NeedsPeopleSearch);
    }

    [Fact]
    public void Dates_alone_are_not_advanced()
    {
        var q = Parse(from: "2026-12-10", to: "2026-12-14").Query!;
        Assert.Equal((new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 14)), (q.From!.Value, q.To!.Value));
        Assert.False(q.NeedsPeopleSearch);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-5L)]
    public void City_key_is_required_and_positive(long? cityKey) => Assert.Equal("cityKey", Parse(cityKey: cityKey).Field);

    [Theory]
    [InlineData(null, "2026-12-14", "from")]
    [InlineData("2026-12-10", null, "to")]
    [InlineData("10-12-2026", "2026-12-14", "from")]
    [InlineData("2026-12-10", "14/12/2026", "to")]
    [InlineData("2026-12-10", "2026-12-09", "to")]
    [InlineData("2026-11-30", "2026-12-14", "from")]
    [InlineData("2026-12-10", "2027-12-12", "to")]
    [InlineData("2026-12-10'; DROP TABLE \"Users\";--", "2026-12-14", "from")]
    public void A_bad_date_pair_names_its_field(string? from, string? to, string field) => Assert.Equal(field, Parse(from: from, to: to).Field);

    [Fact]
    public void Yesterday_and_a_366_day_span_are_the_edges()
    {
        Assert.Null(Parse(from: "2026-12-01", to: "2026-12-01").Field);
        Assert.Null(Parse(from: "2026-12-02", to: "2027-12-02").Field);
        Assert.Equal("to", Parse(from: "2026-12-02", to: "2027-12-03").Field);
    }

    [Theory]
    [InlineData("near", null, null, null, null, "sort")]
    [InlineData(null, "yesterday", null, null, null, "active")]
    [InlineData(null, null, "Female", null, null, "gender")]
    [InlineData(null, null, "O", null, null, "gender")]
    [InlineData(null, null, null, 17, null, "ageMin")]
    [InlineData(null, null, null, 100, null, "ageMin")]
    [InlineData(null, null, null, null, 17, "ageMax")]
    [InlineData(null, null, null, null, 100, "ageMax")]
    [InlineData(null, null, null, 30, 25, "ageMax")]
    [InlineData("near", "yesterday", "X", 5, 5, "sort")]
    public void A_bad_advanced_member_names_its_field(string? sort, string? active, string? gender, int? ageMin, int? ageMax, string field)
        => Assert.Equal(field, Parse(sort: sort, active: active, gender: gender, ageMin: ageMin, ageMax: ageMax).Field);

    [Theory]
    [InlineData("distance", null, null, null, null)]
    [InlineData(null, "today", null, null, null)]
    [InlineData(null, "week", null, null, null)]
    [InlineData(null, "month", null, null, null)]
    [InlineData(null, null, "M", null, null)]
    [InlineData(null, null, "F", null, null)]
    [InlineData(null, null, null, 18, null)]
    [InlineData(null, null, null, null, 99)]
    public void Every_advanced_member_makes_the_query_advanced(string? sort, string? active, string? gender, int? ageMin, int? ageMax)
        => Assert.True(Parse(sort: sort, active: active, gender: gender, ageMin: ageMin, ageMax: ageMax).Query!.NeedsPeopleSearch);

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(210000001L, 1, null)]
    [InlineData(210000001L, 30, null)]
    [InlineData(0L, null, "cityKey")]
    [InlineData(null, 0, "limit")]
    [InlineData(null, 31, "limit")]
    public void Near_parse(long? cityKey, int? limit, string? field) => Assert.Equal(field, TripPeopleHandlers.ParseNear(cityKey, limit));
}

// The two handlers on fakes: one shared read counter, the gates by SWITCH, the district rule of Teleport.
public class PeopleHandlerTests
{
    private static readonly Guid Me = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid DistrictA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid DistrictB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private const long Home = 210000001;
    private const long Away = 210000003;
    private const long SameDistrictCity = 210000002;
    private const long Nowhere = 210000009;

    private static ClaimsPrincipal User(Guid id) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], "test"));

    private sealed class Facts(long? eventCity, bool noUser = false, Guid? ownDistrict = null) : IOutingLimitFacts
    {
        public int Heads;

        public Task<MeHead?> HeadAsync(Guid userId, CancellationToken ct = default)
        {
            Heads++;
            if (noUser) return Task.FromResult<MeHead?>(null);
            var profile = new UserProfile
            {
                UserId = userId, Gender = SocialGenders.Male, EventCityKey = eventCity, OwnDistrictId = ownDistrict, HomeStateName = "Uttarakhand",
            };
            var now = DateTime.UtcNow;
            return Task.FromResult<MeHead?>(new MeHead(userId, "Me", null, null, now, 0, null, null, null, null, false, false, null, false, null, profile, now));
        }

        public Task<OwnerCounts> CountsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(OwnerCounts.Zero);
    }

    private sealed class Limits(SeekerLimits limits) : ISeekerLimits
    {
        public Task<SeekerLimits> GetAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(limits);

        public Task<SeekerLimits> GetLockLimitsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(limits);

        public SeekerLimits ComputeFrom(MeHead head) => limits;
    }

    private sealed class Districts : IOwnDistrict
    {
        public bool CatalogDown;

        private DistrictAnswer Of(long key) => CatalogDown
            ? new DistrictAnswer(DistrictLookup.CatalogUnavailable, null, key)
            : key switch
            {
                Home => new DistrictAnswer(DistrictLookup.Found, new DistrictRefDto { Id = DistrictA, Name = "Nainital" }, key),
                SameDistrictCity => new DistrictAnswer(DistrictLookup.Found, new DistrictRefDto { Id = DistrictA, Name = "Nainital" }, key),
                Away => new DistrictAnswer(DistrictLookup.Found, new DistrictRefDto { Id = DistrictB, Name = "Kullu" }, key),
                Nowhere => new DistrictAnswer(DistrictLookup.NoDistrict, null, key),
                _ => new DistrictAnswer(DistrictLookup.UnknownCity, null, key),
            };

        public Task<DistrictAnswer> OfViewerAsync(Guid? ownDistrictId, CancellationToken ct = default)
            => Task.FromResult(ownDistrictId == DistrictA
                ? new DistrictAnswer(DistrictLookup.Found, new DistrictRefDto { Id = DistrictA, Name = "Nainital" }, null)
                : new DistrictAnswer(DistrictLookup.NoOwnDistrict, null, null));

        public Task<DistrictRefDto?> OfPointAsync(double latitude, double longitude, CancellationToken ct = default)
            => Task.FromResult<DistrictRefDto?>(null);

        public Task<DistrictAnswer> OfCityAsync(long cityKey, CancellationToken ct = default) => Task.FromResult(Of(cityKey));

        public Task<DistrictRefDto?> FindActiveAsync(Guid districtId, CancellationToken ct = default) => Task.FromResult<DistrictRefDto?>(null);
    }

    private sealed class Reader : IPeopleReader
    {
        public List<(Guid District, string? Cursor, int Limit)> NearPages { get; } = [];
        public List<PeopleGoingQuery> Goings { get; } = [];
        public PeopleViewer? Viewer;

        public Task<IReadOnlyList<PersonCardDto>> RecommendedAsync(PeopleViewer viewer, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PersonCardDto>>([]);

        public Task<FriendExploreDto> ExploreAsync(PeopleViewer viewer, CancellationToken ct = default)
            => Task.FromResult(new FriendExploreDto());

        public Task<NearPeopleDto> NearBlockAsync(PeopleViewer viewer, Guid districtId, CancellationToken ct = default)
            => Task.FromResult(new NearPeopleDto());

        public Task<ExploreOutcome<PageDto<PersonCardDto>>> NearPageAsync(
            PeopleViewer viewer, Guid districtId, string? cursor, int limit, CancellationToken ct = default)
        {
            Viewer = viewer;
            NearPages.Add((districtId, cursor, limit));
            return Task.FromResult(cursor == "bad"
                ? ExploreOutcome<PageDto<PersonCardDto>>.Field("cursor")
                : ExploreOutcome<PageDto<PersonCardDto>>.Success(new PageDto<PersonCardDto> { Items = [new PersonCardDto { Name = "Isha" }] }));
        }

        public Task<ExploreOutcome<PeopleGoingDto>> GoingAsync(PeopleViewer viewer, PeopleGoingQuery query, CancellationToken ct = default)
        {
            Viewer = viewer;
            Goings.Add(query);
            return Task.FromResult(query.NeedsPeopleSearch && !viewer.Limits.PeopleSearch
                ? ExploreOutcome<PeopleGoingDto>.Plus(PlusFeatures.PeopleSearch, viewer.Limits)
                : ExploreOutcome<PeopleGoingDto>.Success(new PeopleGoingDto { LockedCount = 2 }));
        }
    }

    private static JsonNode Body(IResult result)
        => JsonNode.Parse(JsonSerializer.Serialize(((IValueHttpResult)result).Value, OutingModel.Wire))!;

    private static Task<IResult> Near(Reader reader, SeekerLimits limits, long? eventCity = Home, long? cityKey = null, string? cursor = null,
        int? limit = null, RecordingLimiter? limiter = null, Districts? districts = null, Facts? facts = null, bool located = true)
    {
        limiter ??= new RecordingLimiter();
        facts ??= new Facts(eventCity, ownDistrict: located ? DistrictA : null);
        return TripPeopleHandlers.Near(User(Me), EdgeHttp.Context(limiter), facts, new Limits(limits),
            districts ?? new Districts(), reader, TimeProvider.System, default, cityKey, cursor, limit);
    }

    private static Task<IResult> Going(Reader reader, SeekerLimits limits, RecordingLimiter? limiter = null, long? cityKey = Home,
        string? gender = null, string? sort = null, Facts? facts = null)
    {
        limiter ??= new RecordingLimiter();
        return TripPeopleHandlers.Going(User(Me), EdgeHttp.Context(limiter), facts ?? new Facts(Home), new Limits(limits), reader,
            TimeProvider.System, default, cityKey, sort: sort, gender: gender);
    }

    [Fact]
    public async Task Both_routes_hit_the_same_counter_once_per_call()
    {
        var limiter = new RecordingLimiter();
        var reader = new Reader();
        await Going(reader, PeopleLimits.AllOn, limiter);
        await Near(reader, PeopleLimits.AllOn, limiter: limiter);
        Assert.Equal(2, limiter.Hits.Count);
        Assert.Equal(limiter.Hits[0], limiter.Hits[1]);
        Assert.StartsWith($"outing:ppl:{Me}:", limiter.Hits[0]);
        Assert.Equal(30, OutingRateLimits.PeopleReadsPerMinute);
    }

    [Fact]
    public async Task Over_the_shared_limit_both_routes_answer_429_with_retry_after_and_read_nothing()
    {
        var limiter = new RecordingLimiter();
        limiter.Deny.Add("outing:ppl:");
        var reader = new Reader();
        var facts = new Facts(Home);
        foreach (var call in new Func<DefaultHttpContext, Task<IResult>>[]
                 {
                     http => TripPeopleHandlers.Going(User(Me), http, facts, new Limits(PeopleLimits.AllOn), reader, TimeProvider.System, default, Home),
                     http => TripPeopleHandlers.Near(User(Me), http, facts, new Limits(PeopleLimits.AllOn), new Districts(), reader, TimeProvider.System, default),
                 })
        {
            var http = EdgeHttp.Context(limiter);
            var result = await call(http);
            Assert.Equal(429, EdgeHttp.Status(result));
            Assert.Equal(SocialErrorTypes.TooManyRequests, (string)Body(result)["error"]!["type"]!);
            Assert.Equal("42", http.Response.Headers["Retry-After"].ToString());
        }
        Assert.Equal(0, facts.Heads);
        Assert.Empty(reader.Goings);
        Assert.Empty(reader.NearPages);
    }

    [Fact]
    public async Task An_invalid_query_is_refused_before_the_counter()
    {
        var limiter = new RecordingLimiter();
        var result = await Going(new Reader(), PeopleLimits.AllOn, limiter, cityKey: null);
        Assert.Equal(400, EdgeHttp.Status(result));
        Assert.Equal("cityKey", (string)Body(result)["data"]!["field"]!);
        Assert.Empty(limiter.Hits);
    }

    [Fact]
    public async Task No_caller_is_401_and_a_missing_user_row_is_401()
    {
        var limiter = new RecordingLimiter();
        var anonymous = await TripPeopleHandlers.Going(new ClaimsPrincipal(new ClaimsIdentity()), EdgeHttp.Context(limiter), new Facts(Home),
            new Limits(PeopleLimits.AllOn), new Reader(), TimeProvider.System, default, Home);
        Assert.Equal(401, EdgeHttp.Status(anonymous));
        Assert.Equal(401, EdgeHttp.Status(await Going(new Reader(), PeopleLimits.AllOn, facts: new Facts(Home, noUser: true))));
        Assert.Equal(401, EdgeHttp.Status(await Near(new Reader(), PeopleLimits.AllOn, facts: new Facts(Home, noUser: true))));
    }

    [Fact]
    public async Task Going_passes_the_viewer_of_the_one_head_statement_and_the_parsed_query()
    {
        var reader = new Reader();
        var facts = new Facts(Home);
        var result = await Going(reader, PeopleLimits.AllOn, gender: "F", sort: "distance", facts: facts);
        Assert.Equal(200, EdgeHttp.Status(result));
        Assert.Equal(1, facts.Heads);
        Assert.Equal((Me, (long?)Home, "Uttarakhand"), (reader.Viewer!.UserId, reader.Viewer.EventCityKey, reader.Viewer.HomeStateName));
        Assert.Equal((Home, PeopleSorts.Distance, PeopleGenders.Female), (reader.Goings[0].CityKey, reader.Goings[0].Sort, reader.Goings[0].Gender));
        Assert.Equal(2, (int)Body(result)["data"]!["lockedCount"]!);
    }

    [Fact]
    public async Task Going_passes_the_cursor_with_the_query()
    {
        var reader = new Reader();
        var limiter = new RecordingLimiter();
        await TripPeopleHandlers.Going(User(Me), EdgeHttp.Context(limiter), new Facts(Home), new Limits(PeopleLimits.AllOn), reader,
            TimeProvider.System, default, Home, cursor: "next");
        Assert.Equal("next", reader.Goings[0].Cursor);
        Assert.False(reader.Goings[0].NeedsPeopleSearch);
    }

    [Fact]
    public async Task An_advanced_filter_with_the_switch_off_is_403_people_search_with_the_plan_state()
    {
        var result = await Going(new Reader(), PeopleLimits.Of(canUpgrade: false, planState: OwnerPlanCardStates.Free), gender: "F");
        Assert.Equal(403, EdgeHttp.Status(result));
        var body = Body(result);
        Assert.Equal(SocialErrorTypes.PlusRequired, (string)body["error"]!["type"]!);
        Assert.Equal(PlusFeatures.PeopleSearch, (string)body["data"]!["feature"]!);
        Assert.False((bool)body["data"]!["canUpgrade"]!);
        Assert.Equal(OwnerPlanCardStates.Free, (string)body["data"]!["planState"]!);
    }

    [Fact]
    public async Task Payment_off_opens_the_filters_for_everybody_because_the_gate_reads_the_switch()
    {
        var paymentOff = PeopleLimits.Of(nearMe: true, travelMode: true, peopleSearch: true, isPlus: false, canUpgrade: false);
        Assert.Equal(200, EdgeHttp.Status(await Going(new Reader(), paymentOff, gender: "F")));
        Assert.Equal(200, EdgeHttp.Status(await Near(new Reader(), paymentOff, cityKey: Away)));
    }

    [Fact]
    public async Task A_plus_flag_without_the_switch_opens_nothing()
    {
        var heldPlus = PeopleLimits.Of(isPlus: true);
        Assert.Equal(403, EdgeHttp.Status(await Going(new Reader(), heldPlus, gender: "F")));
        Assert.Equal(403, EdgeHttp.Status(await Near(new Reader(), heldPlus)));
    }

    [Fact]
    public async Task Near_with_the_switch_off_is_403_near_me_and_reads_no_person()
    {
        var reader = new Reader();
        var result = await Near(reader, PeopleLimits.Of(travelMode: true));
        Assert.Equal(403, EdgeHttp.Status(result));
        Assert.Equal(PlusFeatures.NearMe, (string)Body(result)["data"]!["feature"]!);
        Assert.Empty(reader.NearPages);
    }

    [Fact]
    public async Task Near_of_the_own_district_uses_the_server_written_own_district()
    {
        var reader = new Reader();
        var result = await Near(reader, PeopleLimits.Of(nearMe: true));
        Assert.Equal(200, EdgeHttp.Status(result));
        Assert.Equal((DistrictA, (string?)null, OutingLimits.PeopleNearPageDefault), Assert.Single(reader.NearPages));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Away)]
    [InlineData(Nowhere)]
    public async Task The_own_district_does_not_depend_on_the_event_city(long? eventCity)
    {
        var reader = new Reader();
        var result = await Near(reader, PeopleLimits.Of(nearMe: true), eventCity: eventCity);
        Assert.Equal(200, EdgeHttp.Status(result));
        Assert.Equal(DistrictA, Assert.Single(reader.NearPages).District);
    }

    [Fact]
    public async Task Naming_a_city_of_the_own_district_needs_no_travel_mode()
    {
        var reader = new Reader();
        Assert.Equal(200, EdgeHttp.Status(await Near(reader, PeopleLimits.Of(nearMe: true), cityKey: Home, limit: 30)));
        Assert.Equal(200, EdgeHttp.Status(await Near(reader, PeopleLimits.Of(nearMe: true), cityKey: SameDistrictCity)));
        Assert.Equal([DistrictA, DistrictA], reader.NearPages.Select(p => p.District).ToArray());
        Assert.Equal(30, reader.NearPages[0].Limit);
    }

    [Fact]
    public async Task Another_district_without_travel_mode_is_403_travel_mode()
    {
        var reader = new Reader();
        var result = await Near(reader, PeopleLimits.Of(nearMe: true), cityKey: Away);
        Assert.Equal(403, EdgeHttp.Status(result));
        Assert.Equal(PlusFeatures.TravelMode, (string)Body(result)["data"]!["feature"]!);
        Assert.Empty(reader.NearPages);

        var noDistrict = await Near(reader, PeopleLimits.Of(nearMe: true), cityKey: Nowhere);
        Assert.Equal(403, EdgeHttp.Status(noDistrict));

        var eventCityElsewhere = await Near(reader, PeopleLimits.Of(nearMe: true), eventCity: Away, cityKey: Away);
        Assert.Equal(403, EdgeHttp.Status(eventCityElsewhere));
        Assert.Empty(reader.NearPages);
    }

    [Fact]
    public async Task Another_district_with_travel_mode_is_read_also_without_an_own_district()
    {
        var reader = new Reader();
        var on = PeopleLimits.Of(nearMe: true, travelMode: true);
        Assert.Equal(200, EdgeHttp.Status(await Near(reader, on, cityKey: Away)));
        Assert.Equal(200, EdgeHttp.Status(await Near(reader, on, located: false, cityKey: Away)));
        Assert.Equal([DistrictB, DistrictB], reader.NearPages.Select(p => p.District).ToArray());
    }

    [Fact]
    public async Task No_own_district_and_no_city_key_is_409_location_required()
    {
        var result = await Near(new Reader(), PeopleLimits.Of(nearMe: true, travelMode: true), located: false);
        Assert.Equal(409, EdgeHttp.Status(result));
        Assert.Equal(SocialErrorTypes.LocationRequired, (string)Body(result)["error"]!["type"]!);
    }

    [Fact]
    public async Task A_free_viewer_without_an_own_district_cannot_teleport()
    {
        var result = await Near(new Reader(), PeopleLimits.Of(nearMe: true), located: false, cityKey: Away);
        Assert.Equal(403, EdgeHttp.Status(result));
        Assert.Equal(PlusFeatures.TravelMode, (string)Body(result)["data"]!["feature"]!);
    }

    [Fact]
    public async Task An_unknown_city_key_is_400_city_key_and_a_dead_catalog_refuses_a_teleport_only()
    {
        var on = PeopleLimits.Of(nearMe: true, travelMode: true);
        var unknown = await Near(new Reader(), on, cityKey: 555);
        Assert.Equal(400, EdgeHttp.Status(unknown));
        Assert.Equal("cityKey", (string)Body(unknown)["data"]!["field"]!);

        var down = new Districts { CatalogDown = true };
        Assert.Equal(503, EdgeHttp.Status(await Near(new Reader(), on, cityKey: Away, districts: down)));
        Assert.Equal(200, EdgeHttp.Status(await Near(new Reader(), on, districts: down)));
    }

    [Fact]
    public async Task A_city_in_no_district_is_an_empty_page_and_no_person_read()
    {
        var reader = new Reader();
        var result = await Near(reader, PeopleLimits.Of(nearMe: true, travelMode: true), cityKey: Nowhere);
        Assert.Equal(200, EdgeHttp.Status(result));
        Assert.Empty(Body(result)["data"]!["items"]!.AsArray());
        Assert.Empty(reader.NearPages);
    }

    [Fact]
    public async Task A_bad_cursor_is_400_cursor()
    {
        var result = await Near(new Reader(), PeopleLimits.Of(nearMe: true), cursor: "bad");
        Assert.Equal(400, EdgeHttp.Status(result));
        Assert.Equal("cursor", (string)Body(result)["data"]!["field"]!);
    }
}

// Z22: opens of other people's profiles are capped per user per IST day; the own profile is free.
public class ProfileDayLimitTests
{
    private static readonly Guid Me = Guid.Parse("44444444-4444-4444-8444-444444444444");

    private sealed class Counting : IReadLimiter
    {
        public readonly Dictionary<string, int> Counts = [];
        public readonly List<(string Key, int Max, TimeSpan Window)> Calls = [];

        public Task<RateLimitResult> HitAsync(string windowKey, int max, TimeSpan window)
        {
            Calls.Add((windowKey, max, window));
            var n = Counts[windowKey] = Counts.GetValueOrDefault(windowKey) + 1;
            return Task.FromResult(n <= max ? new RateLimitResult(true, max - n, null) : new RateLimitResult(false, 0, window));
        }
    }

    private static DefaultHttpContext Http(IReadLimiter limiter)
    {
        var services = new ServiceCollection();
        services.AddSingleton(limiter);
        return new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
    }

    [Fact]
    public async Task The_cap_is_300_a_day_on_one_key_per_ist_day_that_lives_26_hours()
    {
        var limiter = new Counting();
        var now = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        Assert.Null(await ProfileHandlers.ProfileDayLimitAsync(Http(limiter), Me, now));
        var call = Assert.Single(limiter.Calls);
        Assert.Equal(($"profile:day:{Me}:20261202", 300, TimeSpan.FromHours(26)), call);
        Assert.Equal(OutingLimits.ProfileOpensPerDay, call.Max);
    }

    [Fact]
    public async Task The_301st_open_is_429_with_the_seconds_until_the_next_ist_day()
    {
        var limiter = new Counting();
        var now = new DateTime(2026, 12, 2, 18, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < OutingLimits.ProfileOpensPerDay; i++)
            Assert.Null(await ProfileHandlers.ProfileDayLimitAsync(Http(limiter), Me, now));

        var http = Http(limiter);
        var denied = await ProfileHandlers.ProfileDayLimitAsync(http, Me, now);
        Assert.Equal(429, EdgeHttp.Status(denied!));
        Assert.Equal("1800", http.Response.Headers["Retry-After"].ToString());
    }

    [Fact]
    public async Task The_ist_day_decides_the_key_and_another_user_has_his_own()
    {
        var limiter = new Counting();
        await ProfileHandlers.ProfileDayLimitAsync(Http(limiter), Me, new DateTime(2026, 12, 2, 18, 29, 59, DateTimeKind.Utc));
        await ProfileHandlers.ProfileDayLimitAsync(Http(limiter), Me, new DateTime(2026, 12, 2, 18, 30, 0, DateTimeKind.Utc));
        await ProfileHandlers.ProfileDayLimitAsync(Http(limiter), Guid.NewGuid(), new DateTime(2026, 12, 2, 18, 30, 0, DateTimeKind.Utc));
        Assert.Equal(3, limiter.Counts.Count);
        Assert.Contains($"profile:day:{Me}:20261202", limiter.Counts.Keys);
        Assert.Contains($"profile:day:{Me}:20261203", limiter.Counts.Keys);
    }

    [Fact]
    public void The_route_counts_before_the_profile_read_and_never_counts_the_own_profile()
    {
        var src = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Api", "Handlers", "Social", "ProfileHandlers.cs"));
        var route = src[src.IndexOf("public static Task<IResult> GetTraveller(", StringComparison.Ordinal)..];
        var cap = route.IndexOf("if (me != userId && await ProfileDayLimitAsync(http, me, DateTime.UtcNow) is { } denied) return denied;", StringComparison.Ordinal);
        var read = route.IndexOf("profiles.TravellerAsync(me, userId, ct)", StringComparison.Ordinal);
        Assert.True(cap > 0 && read > cap);
        Assert.Contains("SocialHttp.ReadAsync(principal, limiter, http", route[..cap]);
    }
}
