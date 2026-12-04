using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Paging;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Integration.People;

// Builds the people reader by hand. Each test works in its own district id, city key and state name, and Recommended tests
// preload the pools in a memory store, so the shared test database never leaks another test's people into a list.
public static class PeopleKit
{
    public static PeopleReader Reader(TestDatabase db, ApplicationDbContext ctx, IFeedPageStore? store = null, ITripCityCatalog? catalog = null,
        Func<ApplicationDbContext>? poolContext = null, bool paymentOn = true, RankedListCache? ranked = null)
    {
        var cache = new OutingFeedCache(store ?? new FeedCacheTests.MemoryStore { Down = true }, new OutingMetrics(), NullLogger<OutingFeedCache>.Instance);
        var scopes = FeedKit.Scopes(poolContext ?? db.CreateContext);
        return new PeopleReader(ctx, scopes, cache, ranked ?? Ranked(db, poolContext), catalog ?? new FeedKit.Catalog(),
            new PlusPlans(new FeedKit.Payment(paymentOn)), TimeProvider.System, NullLogger<PeopleReader>.Instance);
    }

    // The ranked lists of the reader. Pass one instance to several readers to keep a list between their reads.
    public static RankedListCache Ranked(TestDatabase db, Func<ApplicationDbContext>? poolContext = null)
        => new(FeedKit.Scopes(poolContext ?? db.CreateContext), NullLogger<RankedListCache>.Instance);

    public static DateOnly Today => IstTime.TodayIst(DateTime.UtcNow);

    // A live city catalog that knows the given states (the only states that may name a shared pool).
    public static FeedKit.Catalog CatalogOf(params string[] states)
        => new(states.Select((s, i) => new TripCityInfo { CityKey = 990000001 + i, Name = "City " + i, StateName = s }).ToArray());

    public static string NewState() => "Zstate " + Guid.NewGuid().ToString("N")[..10];

    // A discoverable adult seeker, active today, then the given changes.
    public static async Task<Guid> PersonAsync(ApplicationDbContext ctx, string gender = SocialGenders.Male, Action<UserProfile>? profile = null,
        Action<User>? user = null, string name = "Traveller")
    {
        var id = (await BuddySeed.UsersAsync(ctx, 1, name))[0];
        await SocialSeed.ProfileAsync(ctx, id, gender);
        var p = await ctx.Set<UserProfile>().SingleAsync(x => x.UserId == id);
        p.LastActiveDate = Today;
        profile?.Invoke(p);
        if (user is not null) user(await ctx.Users.SingleAsync(x => x.Id == id));
        await ctx.SaveChangesAsync();
        return id;
    }

    public static async Task<List<Guid>> PeopleAsync(ApplicationDbContext ctx, int n, Action<UserProfile>? profile = null)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < n; i++) ids.Add(await PersonAsync(ctx, profile: profile, name: "Traveller" + i));
        return ids;
    }

    public static Action<UserProfile> InDistrict(Guid district, TimeSpan? ago = null)
        => p =>
        {
            p.LastDistrictId = district;
            p.LastDistrictAt = DateTime.UtcNow - (ago ?? TimeSpan.FromHours(1));
        };

    // Every way a person is NOT discoverable (rule 5.1), as a seed of one such person. "no profile" has no UserProfiles row.
    public static readonly (string Label, Func<ApplicationDbContext, Action<UserProfile>, Task<Guid>> Seed)[] Hidden =
    [
        ("private", (c, place) => PersonAsync(c, profile: p => { place(p); p.IsPrivate = true; })),
        ("under review", (c, place) => PersonAsync(c, profile: p => { place(p); p.GenderReviewAt = DateTime.UtcNow; })),
        ("held", (c, place) => PersonAsync(c, profile: place, user: u => u.FriendRequestsHeldUntil = DateTime.UtcNow.AddDays(1))),
        ("inactive", (c, place) => PersonAsync(c, profile: place, user: u => u.IsActive = false)),
        ("non-seeker", (c, place) => PersonAsync(c, profile: place, user: u => u.RoleId = UserRoles.StayOwnerId)),
        ("no name", (c, place) => PersonAsync(c, profile: place, user: u => u.Name = "  ")),
        ("under 18", (c, place) => PersonAsync(c, profile: p =>
        {
            place(p);
            p.BirthYear = (short)(Today.Year - 17);
            p.BirthMonth = (short)Today.Month;
        })),
        ("no profile", async (c, _) => (await BuddySeed.UsersAsync(c, 1, "Bare"))[0]),
    ];

    public static PeopleViewer Viewer(Guid id, bool nearMe = true, bool peopleSearch = true, string? gender = SocialGenders.Male,
        bool underReview = false, long? eventCity = null, string? state = null, string? city = null)
        => RentNearBy.Tests.People.PeopleLimits.Viewer(id, RentNearBy.Tests.People.PeopleLimits.Of(nearMe: nearMe, travelMode: false, peopleSearch: peopleSearch),
            gender, underReview, eventCity, state, city);

    public static FeedCacheTests.MemoryStore StoreWith(params (string Key, IEnumerable<Guid> Ids)[] pools)
    {
        var store = new FeedCacheTests.MemoryStore();
        foreach (var (key, ids) in pools) store.Values[key] = new FeedIdPage(ids.ToList(), null).Serialize();
        return store;
    }

    public static string StateKey(string state) => OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleStateScope(state));

    // Exact plan of the city, starting in startInDays for nights nights.
    public static Task<Guid> PlanAsync(ApplicationDbContext ctx, Guid owner, long city, int startInDays = 10, int nights = 2,
        string visibility = OutingVisibilities.Public, string joinGender = JoinGenders.Anyone, Action<Trip>? change = null)
        => FeedKit.PlanAsync(ctx, owner, city, visibility, joinGender, t =>
        {
            t.StartDate = Today.AddDays(startInDays);
            t.EndDate = t.StartDate.Value.AddDays(nights);
            t.EndsAt = OutingClock.EndsAtExact(t.EndDate.Value);
            change?.Invoke(t);
        });
}
