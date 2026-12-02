using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Filters;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.SeekerOnly;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Limits;

// The write gate on a real database (04 rows 25, 26, 31; R-S6, R-S12): locked, hidden and completed fixtures, every caller.
// Needs RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN on the build machine.
public class OutingWriteGateTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private const string Edit = "/api/v1/trips/{id:guid}";
    private const string Places = "/api/v1/trips/{id:guid}/places";
    private const string Expense = "/api/v1/trips/{tripId:guid}/expenses/{expenseId:guid}";

    private sealed class FixedAccess(OutingRole role) : IOutingAccess
    {
        public int Calls { get; private set; }

        public Task<OutingRole> RoleAsync(Guid me, Guid tripId, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(role);
        }

        public Task<OutingAccess> ReadAsync(Guid me, Guid tripId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> CanSeeAsync(Guid me, Guid tripId, CancellationToken ct = default) => Task.FromResult(role != OutingRole.None);
    }

    private sealed class CountingLimits(ISeekerLimits inner) : ISeekerLimits
    {
        public List<Guid> Asked { get; } = [];

        public Task<SeekerLimits> GetAsync(Guid userId, CancellationToken ct = default)
        {
            Asked.Add(userId);
            return inner.GetAsync(userId, ct);
        }

        public Task<SeekerLimits> GetLockLimitsAsync(Guid userId, CancellationToken ct = default) => inner.GetLockLimitsAsync(userId, ct);

        public SeekerLimits ComputeFrom(MeHead head) => inner.ComputeFrom(head);
    }

    private sealed record Answer(bool Passed, int Status, string? Type, string Body, int AccessCalls, List<Guid> LimitsAsked);

    private async Task<Answer> InvokeAsync(string method, string pattern, Guid tripId, Guid caller, OutingRole role = OutingRole.Joined, bool plus = false)
    {
        await using var ctx = CreateContext();
        var access = new FixedAccess(role);
        var limits = new CountingLimits(SocialTestSeams.Limits(plus ? 10 : 4, plus));
        var services = new ServiceCollection();
        services.AddSingleton(ctx);
        services.AddSingleton<IOutingAccess>(access);
        services.AddSingleton<ISeekerLimits>(limits);
        var http = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, caller.ToString())], "test")),
        };
        http.Request.Method = method;
        http.Request.RouteValues[pattern.Contains("{tripId", StringComparison.Ordinal) ? "tripId" : "id"] = tripId.ToString();
        http.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0, EndpointMetadataCollection.Empty, pattern));

        var passed = false;
        var result = await new OutingWriteGateFilter().InvokeAsync(new DefaultEndpointFilterInvocationContext(http), _ =>
        {
            passed = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });
        if (passed) return new Answer(true, 200, null, string.Empty, access.Calls, limits.Asked);
        var body = (ApiResponse<object>)((IValueHttpResult)result!).Value!;
        var json = System.Text.Json.JsonSerializer.Serialize(body, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        return new Answer(false, ((IStatusCodeHttpResult)result).StatusCode ?? 0, body.Error?.Type, json, access.Calls, limits.Asked);
    }

    private async Task<Guid> FixtureAsync(Guid owner, string kind, string fixture)
    {
        var id = (await SeedAsync(owner, kind, 1))[0];
        await using var ctx = CreateContext();
        var at = DateTime.UtcNow.AddMinutes(-1);
        switch (fixture)
        {
            case "locked":
                await ctx.Trips.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedAt, at));
                break;
            case "hidden":
                await ctx.Trips.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.HiddenByAdminAt, at));
                break;
            case "completed":
                await ctx.Trips.Where(t => t.Id == id).ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.State, OutingStates.Completed).SetProperty(t => t.CompletedAt, at));
                break;
        }
        return id;
    }

    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task An_open_outing_passes_with_one_read_and_no_other_call(string kind)
    {
        var owner = await SeekerAsync();
        var id = await FixtureAsync(owner, kind, "open");
        var answer = await InvokeAsync("PUT", Edit, id, owner);
        Assert.True(answer.Passed);
        Assert.Equal(0, answer.AccessCalls);
        Assert.Empty(answer.LimitsAsked);
    }

    [IntegrationTheory]
    [InlineData(P, "plan")]
    [InlineData(E, "event")]
    public async Task Owner_of_a_locked_outing_reads_why_with_his_own_plan_facts(string kind, string wire)
    {
        var owner = await SeekerAsync();
        var id = await FixtureAsync(owner, kind, "locked");
        var answer = await InvokeAsync("PUT", Places, id, owner);
        Assert.Equal((false, 409, SocialErrorTypes.ItemLockedByPlan), (answer.Passed, answer.Status, answer.Type));
        Assert.Contains($"\"kind\":\"{wire}\"", answer.Body);
        Assert.Contains("\"canUpgrade\":true", answer.Body);
        Assert.Contains("\"planState\":\"Free\"", answer.Body);
        Assert.Contains("\"lockReason\":\"plan\"", answer.Body);
        Assert.Equal([owner], answer.LimitsAsked);
        Assert.Equal(0, answer.AccessCalls);
    }

    [IntegrationFact]
    public async Task Entitled_owner_above_the_paid_limit_reads_over_limit()
    {
        var owner = await SeekerAsync();
        var id = await FixtureAsync(owner, P, "locked");
        var answer = await InvokeAsync("PUT", Edit, id, owner, plus: true);
        Assert.Contains("\"lockReason\":\"overLimit\"", answer.Body);
        Assert.Contains("\"canUpgrade\":false", answer.Body);
    }

    // R-S12: a member never reads a word about the owner's subscription, and the owner's limits are never read for him.
    [IntegrationTheory]
    [InlineData(OutingRole.Joined)]
    [InlineData(OutingRole.Invitee)]
    [InlineData(OutingRole.Visitor)]
    public async Task Everyone_else_on_a_locked_outing_reads_read_only_with_no_billing_word(OutingRole role)
    {
        var owner = await SeekerAsync();
        var other = await SeekerAsync();
        var id = await FixtureAsync(owner, P, "locked");
        var answer = await InvokeAsync("POST", "/api/v1/trips/{id:guid}/join-requests", id, other, role);
        Assert.Equal((false, 409, SocialErrorTypes.OutingReadOnly), (answer.Passed, answer.Status, answer.Type));
        Assert.Empty(answer.LimitsAsked);
        var lower = answer.Body.ToLowerInvariant();
        foreach (var word in new[] { "lock", "subscri", "planstate", "canupgrade", "plus", "limit" }) Assert.DoesNotContain(word, lower);
        Assert.Contains("\"data\":null", answer.Body);
    }

    // A caller who may not see the outing gets the one 404 shape, never a hint that it exists.
    [IntegrationTheory]
    [InlineData("locked")]
    [InlineData("hidden")]
    [InlineData("completed")]
    public async Task A_caller_who_cannot_see_it_reads_not_found(string fixture)
    {
        var owner = await SeekerAsync();
        var stranger = await SeekerAsync();
        var id = await FixtureAsync(owner, P, fixture);
        var answer = await InvokeAsync("PUT", Edit, id, stranger, OutingRole.None);
        Assert.Equal((false, 404, SocialErrorTypes.TripNotFound), (answer.Passed, answer.Status, answer.Type));
    }

    // R-S6.
    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_hidden_outing_refuses_every_write_with_outing_hidden(bool asOwner)
    {
        var owner = await SeekerAsync();
        var member = await SeekerAsync();
        var id = await FixtureAsync(owner, E, "hidden");
        var answer = await InvokeAsync("PUT", Edit, id, asOwner ? owner : member);
        Assert.Equal((false, 409, SocialErrorTypes.OutingHidden), (answer.Passed, answer.Status, answer.Type));
        Assert.Empty(answer.LimitsAsked);
        Assert.False((await InvokeAsync("PUT", Expense, id, owner)).Passed);
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_completed_outing_refuses_edits_but_keeps_its_after_trip_writes(bool asOwner)
    {
        var owner = await SeekerAsync();
        var member = await SeekerAsync();
        var id = await FixtureAsync(owner, P, "completed");
        var caller = asOwner ? owner : member;
        var edit = await InvokeAsync("PUT", Places, id, caller);
        Assert.Equal((false, 409, SocialErrorTypes.TripCompleted), (edit.Passed, edit.Status, edit.Type));
        Assert.True((await InvokeAsync("PUT", Expense, id, caller)).Passed);
        Assert.True((await InvokeAsync("POST", "/api/v1/trips/{tripId:guid}/complete", id, caller)).Passed);
        Assert.True((await InvokeAsync("PUT", "/api/v1/trips/{tripId:guid}/mute", id, caller)).Passed);
    }

    // A locked outing takes no new expense (04 4.1), unlike a completed one.
    [IntegrationFact]
    public async Task A_locked_outing_refuses_a_new_expense_and_allows_settling()
    {
        var owner = await SeekerAsync();
        var id = await FixtureAsync(owner, P, "locked");
        Assert.Equal(SocialErrorTypes.ItemLockedByPlan, (await InvokeAsync("PUT", Expense, id, owner)).Type);
        Assert.True((await InvokeAsync("POST", "/api/v1/trips/{tripId:guid}/payments/said-paid", id, owner)).Passed);
    }

    [IntegrationTheory]
    [InlineData("GET", "/api/v1/trips/{id:guid}")]
    [InlineData("GET", "/api/v1/trips/{id:guid}/members")]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}")]
    [InlineData("POST", "/api/v1/trips/{id:guid}/leave")]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}/members/{userId:guid}")]
    [InlineData("DELETE", "/api/v1/trips/{id:guid}/invites/{userId:guid}")]
    [InlineData("POST", "/api/v1/trips/{tripId:guid}/payments/{paymentId:guid}/received")]
    public async Task Allow_listed_writes_pass_on_every_fixture(string method, string pattern)
    {
        var owner = await SeekerAsync();
        foreach (var fixture in new[] { "locked", "hidden", "completed" })
        {
            var id = await FixtureAsync(owner, P, fixture);
            Assert.True((await InvokeAsync(method, pattern, id, owner)).Passed, $"{method} {pattern} on {fixture}");
        }
    }

    [IntegrationFact]
    public async Task A_route_without_a_trip_id_or_an_unknown_id_passes_to_its_handler()
    {
        var me = await SeekerAsync();
        Assert.True((await InvokeAsync("POST", "/api/v1/trips/{id:guid}/invites", Guid.NewGuid(), me)).Passed);
        await using var ctx = CreateContext();
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(ctx).BuildServiceProvider() };
        http.Request.Method = "POST";
        http.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/trips"), 0, EndpointMetadataCollection.Empty, null));
        var passed = false;
        await new OutingWriteGateFilter().InvokeAsync(new DefaultEndpointFilterInvocationContext(http), _ =>
        {
            passed = true;
            return ValueTask.FromResult<object?>(null);
        });
        Assert.True(passed);
    }

    // Row 31: the real endpoint table. Every write route of /trips that names a trip id is allow-listed or refuses the locked
    // fixture, for the owner and for a member.
    [IntegrationFact]
    public async Task Every_trip_write_route_is_allow_listed_or_refuses_a_locked_outing()
    {
        var owner = await SeekerAsync();
        var member = await SeekerAsync();
        var id = await FixtureAsync(owner, P, "locked");
        var routes = OutingLockRouteCoverageTests.TripWriteRoutes();
        Assert.NotEmpty(routes);
        foreach (var (method, pattern) in routes)
        {
            var allowed = OutingLockRules.WriteAllowed(method, pattern);
            var asOwner = await InvokeAsync(method, pattern, id, owner);
            var asMember = await InvokeAsync(method, pattern, id, member);
            Assert.True(asOwner.Passed == allowed, $"{method} {pattern}: owner passed={asOwner.Passed}");
            Assert.True(asMember.Passed == allowed, $"{method} {pattern}: member passed={asMember.Passed}");
            if (allowed) continue;
            Assert.Equal(SocialErrorTypes.ItemLockedByPlan, asOwner.Type);
            Assert.Equal(SocialErrorTypes.OutingReadOnly, asMember.Type);
        }
    }
}
