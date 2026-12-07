using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Explore;

// Seams of ExploreReader for composition tests. Every seam call that costs a statement in the real implementation is
// counted (Statements), so the budgets of EXPLORE_ARCH 11 are checked at the composition level.
public sealed class ExploreKit
{
    public Guid Me { get; } = Guid.NewGuid();
    public long? EventCity { get; set; } = 210000100;
    public Guid? OwnDistrict { get; set; }
    public bool NoUser { get; set; }
    public SeekerLimits Limits { get; set; } = LimitsOf(nearMe: false, travelMode: false);

    public FakeFacts Facts { get; }
    public FakeFeed Feed { get; } = new();
    public FakeCounts Counts { get; } = new();
    public FakeDistricts Districts { get; } = new();
    public FakePeople People { get; } = new();

    public ExploreKit() => Facts = new FakeFacts(this);

    public int Statements => Facts.Calls + Feed.OverlayCalls + Feed.EventCalls + Feed.RideCalls + People.Statements;

    public ExploreReader Reader() => new(Facts, new LimitsOf2(this), Feed, Counts, Districts, People);

    public static SeekerLimits LimitsOf(bool nearMe = false, bool travelMode = false, bool peopleSearch = false)
        => new(false, true, 2, 2, 3, 3, 3, false, nearMe, travelMode, false, false, peopleSearch,
            OwnerPlanCardStates.Free, null, 2, 10, 2, 6);

    public static OutingCardDto Card(Guid id, string kind = OutingKinds.Plan) => new() { TripId = id, Kind = kind, Title = "T" + id.ToString("N")[..4] };

    public static PersonCardDto Person(string name) => new() { UserId = Guid.NewGuid(), Name = name, Initial = name[..1] };

    public static DestinationDto City(long key, string name, int plans) => new() { CityKey = key, Name = name, ActivePlans = plans };

    public static DistrictAnswer Found(Guid id, string name, long? city) => new(DistrictLookup.Found, new DistrictRefDto { Id = id, Name = name }, city);

    private sealed class LimitsOf2(ExploreKit kit) : ISeekerLimits
    {
        public Task<SeekerLimits> GetAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(kit.Limits);

        public Task<SeekerLimits> GetLockLimitsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(kit.Limits);

        public SeekerLimits ComputeFrom(MeHead head) => kit.Limits;
    }

    public sealed class FakeFacts(ExploreKit kit) : IOutingLimitFacts
    {
        public int Calls { get; private set; }

        public Task<MeHead?> HeadAsync(Guid userId, CancellationToken ct = default)
        {
            Calls++;
            if (kit.NoUser) return Task.FromResult<MeHead?>(null);
            var profile = new UserProfile
            {
                UserId = userId, Gender = "M", EventCityKey = kit.EventCity, OwnDistrictId = kit.OwnDistrict, HomeStateName = "Uttarakhand",
            };
            return Task.FromResult<MeHead?>(new MeHead(userId, "Me", null, null, DateTime.UtcNow, 0, null, null, null, null, false, false,
                null, false, null, profile, DateTime.UtcNow));
        }

        public Task<OwnerCounts> CountsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(OwnerCounts.Zero);
    }

    public sealed class FakeFeed : IExploreFeed
    {
        public Dictionary<string, List<Guid>> Rails { get; } = new() { [FeedSorts.Popular] = [], [FeedSorts.Start] = [] };
        public List<Guid> Latest { get; } = [];
        public Dictionary<Guid, OutingCardDto> Cards { get; } = [];
        public HashSet<Guid> HiddenForViewer { get; } = [];
        public List<EventScope> ScopesSeen { get; } = [];
        public List<IReadOnlyList<Guid>> OverlayIds { get; } = [];
        public List<Guid> DistrictsRead { get; } = [];
        public PageDto<OutingCardDto> DistrictPage { get; set; } = new();
        public int OverlayCalls { get; private set; }
        public int EventCalls { get; private set; }

        public List<string> RailsAsked { get; } = [];
        public List<EventScope> PagesStarted { get; } = [];
        public int RailsAskedAtStart { get; private set; } = -1;

        public List<Guid> Rides { get; } = [];
        public List<Guid?> RideDistrictsStarted { get; } = [];
        public List<Guid> RideDistrictsRead { get; } = [];
        public int RideCalls { get; private set; }

        public void StartHomePages(EventScope scope, Guid? rideDistrict = null, CancellationToken ct = default)
        {
            PagesStarted.Add(scope);
            RideDistrictsStarted.Add(rideDistrict);
            RailsAskedAtStart = RailsAsked.Count;
        }

        public Task<IReadOnlyList<Guid>> RideSquadIdsAsync(Guid me, Guid districtId, CancellationToken ct = default)
        {
            RideCalls++;
            RideDistrictsRead.Add(districtId);
            return Task.FromResult<IReadOnlyList<Guid>>(Rides.ToList());
        }

        public Task<IReadOnlyList<Guid>> RailIdsAsync(Guid me, string sort, int take, CancellationToken ct = default)
        {
            RailsAsked.Add(sort);
            return Task.FromResult<IReadOnlyList<Guid>>(Rails[sort].Take(take).ToList());
        }

        public Task<IReadOnlyList<Guid>> LatestEventIdsAsync(Guid me, EventScope scope, CancellationToken ct = default)
        {
            ScopesSeen.Add(scope);
            return Task.FromResult<IReadOnlyList<Guid>>(Latest.ToList());
        }

        public Task<IReadOnlyList<OutingCardDto>> CardsAsync(Guid me, IReadOnlyList<Guid> ids, CancellationToken ct = default)
        {
            OverlayIds.Add(ids);
            if (ids.Count > 0) OverlayCalls++;
            return Task.FromResult<IReadOnlyList<OutingCardDto>>(
                ids.Where(id => Cards.ContainsKey(id) && !HiddenForViewer.Contains(id)).Select(id => Cards[id]).ToList());
        }

        public Task<PageDto<OutingCardDto>> DistrictEventsAsync(Guid me, Guid districtId, string? cursor, int limit, CancellationToken ct = default)
        {
            EventCalls++;
            DistrictsRead.Add(districtId);
            return Task.FromResult(DistrictPage);
        }
    }

    public sealed class FakeCounts : IDestinationCounts
    {
        public List<DestinationDto> Top { get; set; } = [];

        // Set = the read stays pending until the test completes it.
        public TaskCompletionSource? Hold { get; set; }
        public int Calls { get; private set; }

        public async Task<IReadOnlyList<DestinationDto>> TopAsync(CancellationToken ct = default)
        {
            Calls++;
            if (Hold is not null) await Hold.Task;
            return Top;
        }
    }

    public sealed class FakeDistricts : IOwnDistrict
    {
        public Dictionary<long, DistrictAnswer> ByCity { get; } = [];
        public bool CatalogDown { get; set; }
        public int CityLookups { get; private set; }
        public int ViewerLookups { get; private set; }

        public Task<DistrictAnswer> OfViewerAsync(Guid? ownDistrictId, CancellationToken ct = default)
        {
            ViewerLookups++;
            var own = ownDistrictId is { } id ? ByCity.Values.Select(a => a.District).FirstOrDefault(d => d?.Id == id) : null;
            return Task.FromResult(own is null
                ? new DistrictAnswer(DistrictLookup.NoOwnDistrict, null, null)
                : new DistrictAnswer(DistrictLookup.Found, own, null));
        }

        public Task<DistrictRefDto?> OfPointAsync(double latitude, double longitude, CancellationToken ct = default)
            => Task.FromResult<DistrictRefDto?>(null);

        public Task<DistrictAnswer> OfCityAsync(long cityKey, CancellationToken ct = default)
        {
            CityLookups++;
            return Task.FromResult(Lookup(cityKey));
        }

        public Task<DistrictRefDto?> FindActiveAsync(Guid districtId, CancellationToken ct = default)
            => Task.FromResult(ByCity.Values.Select(a => a.District).FirstOrDefault(d => d?.Id == districtId));

        private DistrictAnswer Lookup(long city)
        {
            if (CatalogDown) return new DistrictAnswer(DistrictLookup.CatalogUnavailable, null, city);
            return ByCity.TryGetValue(city, out var a) ? a : new DistrictAnswer(DistrictLookup.UnknownCity, null, city);
        }
    }

    public sealed class FakePeople : IPeopleReader
    {
        public List<PersonCardDto> Recommended { get; set; } = [];
        public List<PersonCardDto> Near { get; set; } = [];
        public int NearPool { get; set; }
        public int Statements { get; private set; }
        public List<Guid> NearDistricts { get; } = [];
        public PeopleViewer? LastViewer { get; private set; }

        public Task<IReadOnlyList<PersonCardDto>> RecommendedAsync(PeopleViewer viewer, CancellationToken ct = default)
        {
            Statements++;
            LastViewer = viewer;
            return Task.FromResult<IReadOnlyList<PersonCardDto>>(Recommended.Count < OutingLimits.RecommendedMin ? [] : Recommended);
        }

        public Task<FriendExploreDto> ExploreAsync(PeopleViewer viewer, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<NearPeopleDto> NearBlockAsync(PeopleViewer viewer, Guid districtId, CancellationToken ct = default)
        {
            NearDistricts.Add(districtId);
            LastViewer = viewer;
            if (!viewer.Limits.NearMe)
                return Task.FromResult(new NearPeopleDto { State = NearPeopleStates.Locked, LockedCount = Math.Min(NearPool, OutingLimits.PeopleNearLockedMax) });
            Statements++;
            return Task.FromResult(new NearPeopleDto { State = NearPeopleStates.Open, Items = Near });
        }

        public Task<ExploreOutcome<PageDto<PersonCardDto>>> NearPageAsync(PeopleViewer viewer, Guid districtId, string? cursor, int limit, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<ExploreOutcome<PeopleGoingDto>> GoingAsync(PeopleViewer viewer, PeopleGoingQuery query, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
