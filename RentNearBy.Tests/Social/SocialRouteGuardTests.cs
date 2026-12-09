using static RentNearBy.Tests.SeekerOnly.SeekerRouteTable;

namespace RentNearBy.Tests.Social;

// ARCHITECTURE section 4: 25 /api/v1/social routes, all SeekerOnly except onboarding (any logged-in role); the admin routes are AdminOnly.
public class SocialRouteGuardTests
{
    private const string Onboarding = "PUT /api/v1/social/me/onboarding";

    private static readonly string[] AdminRoutes =
    [
        "GET /api/v1/admin/reports/{id:guid}/snapshot",
        "POST /api/v1/admin/trips/{id:guid}/hide",
        "POST /api/v1/admin/trips/{id:guid}/unhide",
        "GET /api/v1/admin/feedback",
        "DELETE /api/v1/admin/feedback",
        "GET /api/v1/admin/outings/health",
        "PUT /api/v1/admin/users/{id:guid}/social-hold",
        "PUT /api/v1/admin/users/{id:guid}/identity",
    ];

    private static bool IsSocial(string key) =>
        key.Contains(" /api/v1/social/", StringComparison.Ordinal) || key.EndsWith(" /api/v1/social", StringComparison.Ordinal);

    [Fact]
    public void Social_routes_are_seeker_only_except_onboarding()
    {
        var social = Routes.Where(r => IsSocial(r.Key)).ToList();
        Assert.Equal(28, social.Count);
        foreach (var (key, route) in social.Where(r => r.Key != Onboarding))
            Assert.True(route.Policies.SequenceEqual([AuthPolicies.SeekerOnly]), key);
        var onboarding = Route(Onboarding);
        Assert.NotEmpty(onboarding.Authorize);
        Assert.DoesNotContain(AuthPolicies.SeekerOnly, onboarding.Policies);
        Assert.False(onboarding.AllowAnonymous);
    }

    // The five Explore and What's Happening routes (TripExploreEndpoints) took the gate total from 124 to 129; report reasons then
    // opened to every signed-in role (stay owners and drivers report travellers), so the later total of 130 is 129. The paged
    // lists added three more (place name index, expense history page, earlier payments): 132.
    private static readonly string[] ExploreRoutes =
    [
        "GET /api/v1/trips/explore",
        "GET /api/v1/trips/next-up",
        "GET /api/v1/trips/destinations",
        "GET /api/v1/trips/happening",
        "GET /api/v1/trips/people",
        "GET /api/v1/trips/people/near",
    ];

    [Fact]
    public void Seeker_lists_hold_27_social_routes_and_the_gate_total_is_136()
    {
        Assert.Equal(22, SeekerOnly.SeekerRouteTable.Social.Length);
        Assert.Equal(27, Seeker.Count(IsSocial));
        // GET /trips/next-up (the Home card, trip reminders 2026-12-04) is the 126th; the chat sync and telemetry routes (2026-12-06) make 127; the traveller photos list and batch (2026-12-09) make 129; the official chat (2026-12-09) adds read, mute and the page: 132; the photo check adds status, sessions, frames and checks (2026-12-09): 136.
        Assert.Equal(136, Seeker.Length);
        foreach (var key in ExploreRoutes)
        {
            Assert.Contains(key, Seeker);
            Assert.True(Route(key).Policies.SequenceEqual([AuthPolicies.SeekerOnly]), key);
        }
        Assert.DoesNotContain(Onboarding, Seeker);
        Assert.Contains(Onboarding, OpenUser);
    }

    [Fact]
    public void Social_admin_routes_are_admin_only()
    {
        foreach (var key in AdminRoutes)
        {
            var route = Route(key);
            Assert.Contains("AdminOnly", route.Policies);
            Assert.DoesNotContain(AuthPolicies.SeekerOnly, route.Policies);
            Assert.False(route.AllowAnonymous, key);
        }
    }

    [Fact]
    public void Retired_buddy_and_social_trip_routes_are_not_mapped()
    {
        Assert.DoesNotContain(Routes.Keys, k => k.Contains(" /api/v1/buddies", StringComparison.Ordinal));
        Assert.DoesNotContain(Routes.Keys, k => k.Contains(" /api/v1/social/trips", StringComparison.Ordinal));
        Assert.DoesNotContain(Routes.Keys, k => k.Contains(" /api/v1/social/buddies", StringComparison.Ordinal));
        Assert.DoesNotContain(Routes.Keys, k => k.Contains(" /api/v1/social/join-requests", StringComparison.Ordinal));
        Assert.DoesNotContain(Routes.Keys, k => k.Contains(" /api/v1/admin/social/", StringComparison.Ordinal));
    }
}
