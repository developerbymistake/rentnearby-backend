using static RentNearBy.Tests.SeekerOnly.SeekerRouteTable;

namespace RentNearBy.Tests.Explore;

// The five Explore / Happening routes: mapped on the /api/v1/trips group, listed in the seeker route table, SeekerOnly
// (a non-seeker gets the existing SeekerOnly 403 of SeekerForbiddenResultHandler), and no other group carries them.
public class ExploreRouteTests
{
    public static readonly string[] Five =
    [
        "GET /api/v1/trips/explore",
        "GET /api/v1/trips/destinations",
        "GET /api/v1/trips/happening",
        "GET /api/v1/trips/people",
        "GET /api/v1/trips/people/near",
    ];

    [Fact]
    public void The_five_routes_are_mapped_and_in_the_seeker_list()
    {
        foreach (var key in Five)
        {
            Assert.True(Routes.ContainsKey(key), key + " is not mapped");
            Assert.Contains(key, RentNearBy.Tests.SeekerOnly.SeekerRouteTable.Outings);
            Assert.Contains(key, Seeker);
        }
    }

    [Fact]
    public void The_five_routes_carry_exactly_the_seeker_policy_and_need_a_token()
    {
        foreach (var key in Five)
        {
            var r = Route(key);
            Assert.True(r.Policies.SequenceEqual([AuthPolicies.SeekerOnly]), $"{key}: [{string.Join(", ", r.Policies)}]");
            Assert.False(r.AllowAnonymous, key);
        }
    }

    [Fact]
    public async Task The_next_up_route_is_seeker_only()
    {
        const string key = "GET /api/v1/trips/next-up";
        Assert.Contains(key, Seeker);
        var route = Route(key);
        Assert.True(route.Policies.SequenceEqual([AuthPolicies.SeekerOnly]), key);
        Assert.False(route.AllowAnonymous);
        Assert.False(await AllowsAsync(route, User(UserRoles.StayOwner)));
        Assert.True(await AllowsAsync(route, User(UserRoles.Seeker)));
    }

    [Fact]
    public async Task A_non_seeker_is_refused_and_a_seeker_passes()
    {
        foreach (var key in Five)
        {
            var route = Route(key);
            Assert.False(await AllowsAsync(route, User(UserRoles.StayOwner)), $"{key}: a Stay Owner passed");
            Assert.False(await AllowsAsync(route, User(UserRoles.TaxiDriver)), $"{key}: a Taxi Driver passed");
            Assert.False(await AllowsAsync(route, AdminUser()), $"{key}: an admin token passed");
            Assert.True(await AllowsAsync(route, User(UserRoles.Seeker)), $"{key}: a seeker was refused");
        }
    }

    [Fact]
    public void No_people_explore_or_happening_group_exists_outside_trips()
    {
        var stray = Routes.Keys.Where(k =>
            k.Contains("/api/v1/people", StringComparison.Ordinal) || k.Contains("/api/v1/explore", StringComparison.Ordinal)
            || k.Contains("/api/v1/happening", StringComparison.Ordinal)).ToList();
        Assert.Empty(stray);
    }

    [Fact]
    public void The_explore_endpoints_are_mapped_on_the_trips_group_of_the_route_map()
    {
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Extensions", "ApiRouteMap.cs"));
        var group = src.IndexOf("app.MapGroup(\"/api/v1/trips\")", StringComparison.Ordinal);
        var end = src.IndexOf(';', group);
        var block = src[group..end];
        Assert.Contains(".AddEndpointFilter<TripPlannerGateFilter>()", block);
        Assert.Contains(".WithOutingWriteGate()", block);
        Assert.Contains(".MapTripExploreEndpoints()", block);
        Assert.Equal(1, CountOf(src, "MapTripExploreEndpoints"));
    }

    private static int CountOf(string text, string word)
    {
        var n = 0;
        for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + word.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    internal static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new Xunit.Sdk.XunitException("RentNearBy.sln not found");
    }
}
