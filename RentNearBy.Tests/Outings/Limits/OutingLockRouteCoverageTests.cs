using System.Text.RegularExpressions;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Tests.SeekerOnly;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Limits;

// Row 31 without a database: the real /api/v1 route table (built through ApiRouteMap) against the allow-list, and the route
// map source against the rule "every /trips group carries the write gate". The fixtures run in OutingWriteGateTests.
public class OutingLockRouteCoverageTests
{
    private static readonly string[] TripIdPrefixes = ["/api/v1/trips/{id:guid}", "/api/v1/trips/{tripId:guid}"];

    // The only shapes a locked, hidden or finished outing still takes.
    private static readonly Regex[] AllowedShapes =
    [
        new(@"^DELETE /api/v1/trips/\{id:guid\}$"),
        new(@"^POST /api/v1/trips/\{(id|tripId):guid\}/leave$"),
        new(@"^DELETE /api/v1/trips/\{(id|tripId):guid\}/members/\{userId:guid\}$"),
        new(@"^DELETE /api/v1/trips/\{(id|tripId):guid\}/invites/\{userId:guid\}$"),
        new(@"^POST /api/v1/trips/\{(id|tripId):guid\}/payments/"),
    ];

    internal static IReadOnlyList<(string Method, string Pattern)> TripWriteRoutes()
        => SeekerRouteTable.Routes.Keys
            .Select(k => k.Split(' ', 2))
            .Select(p => (Method: p[0], Pattern: p[1]))
            .Where(r => !OutingLockRules.IsRead(r.Method) && TripIdPrefixes.Any(prefix => r.Pattern.StartsWith(prefix, StringComparison.Ordinal)))
            .OrderBy(r => r.Pattern, StringComparer.Ordinal).ThenBy(r => r.Method, StringComparer.Ordinal)
            .ToList();

    [Fact]
    public void The_table_has_trip_write_routes_of_both_key_names()
    {
        var routes = TripWriteRoutes();
        Assert.Contains(routes, r => r.Pattern.StartsWith(TripIdPrefixes[0], StringComparison.Ordinal));
        Assert.Contains(routes, r => r.Method == "PUT" && r.Pattern == "/api/v1/trips/{id:guid}");
        Assert.Contains(routes, r => r.Method == "DELETE" && r.Pattern == "/api/v1/trips/{id:guid}");
    }

    // A new write route is refused on a locked outing unless someone adds its shape here on purpose.
    [Fact]
    public void Allow_listed_routes_are_exactly_the_known_shapes()
    {
        foreach (var (method, pattern) in TripWriteRoutes())
        {
            var key = $"{method} {pattern}";
            var known = AllowedShapes.Any(rx => rx.IsMatch(key));
            Assert.True(OutingLockRules.WriteAllowed(method, pattern) == known, $"{key}: allow-list says {!known}, the known shapes say {known}");
        }
    }

    [Fact]
    public void Every_refused_route_names_the_trip_under_a_key_the_filter_reads()
    {
        foreach (var (method, pattern) in TripWriteRoutes().Where(r => !OutingLockRules.WriteAllowed(r.Method, r.Pattern)))
            Assert.Matches(@"^/api/v1/trips/\{(id|tripId):guid\}", pattern);
    }

    // The gate is an endpoint filter of the GROUP: a /trips group without it leaves a locked outing writable.
    [Fact]
    public void Every_trips_route_group_carries_the_write_gate()
    {
        var groups = 0;
        foreach (var (path, text) in OutingModel.Sources("RentNearBy.Api", "Extensions"))
        {
            var mapped = Regex.Matches(text, "MapGroup\\(\"/api/v1/trips\"\\)").Count;
            if (mapped == 0) continue;
            var gated = Regex.Matches(text, "AddEndpointFilter<OutingWriteGateFilter>\\(\\)").Count + Regex.Matches(text, "\\.WithOutingWriteGate\\(\\)").Count;
            Assert.True(gated >= mapped, $"{path}: {mapped} /trips groups, {gated} with the write gate");
            groups += mapped;
        }
        Assert.True(groups >= 5, $"{groups} /trips groups found");
    }

    [Fact]
    public void The_old_filter_name_is_gone()
    {
        foreach (var project in new[] { "RentNearBy.Api", "RentNearBy.Infrastructure", "RentNearBy.Core" })
            foreach (var (path, text) in OutingModel.Sources(project))
            {
                Assert.False(text.Contains("TripPlanPauseFilter", StringComparison.Ordinal), $"{path}: TripPlanPauseFilter");
                Assert.False(text.Contains("OutingLockFilter", StringComparison.Ordinal), $"{path}: OutingLockFilter");
                Assert.False(text.Contains("TripInactiveByPlan", StringComparison.Ordinal), $"{path}: TripInactiveByPlan");
            }
    }

    // The limits are read once per request: the gate, the guard and the reconcile all go through the scoped memo.
    [Fact]
    public void The_gate_reads_the_caller_limits_only_for_the_owner_of_a_locked_outing()
    {
        var filter = OutingModel.Sources("RentNearBy.Api", "Filters").Single(f => f.Path.EndsWith("OutingWriteGate.cs", StringComparison.Ordinal)).Text;
        Assert.Single(Regex.Matches(filter, "GetRequiredService<ISeekerLimits>"));
        Assert.True(filter.IndexOf("refusal != SocialErrorTypes.ItemLockedByPlan", StringComparison.Ordinal)
                    < filter.IndexOf("GetRequiredService<ISeekerLimits>", StringComparison.Ordinal));
        Assert.Contains("OutingLockRules.WriteAllowed", filter);
        Assert.DoesNotContain("GetLockLimitsAsync", filter);
    }
}
