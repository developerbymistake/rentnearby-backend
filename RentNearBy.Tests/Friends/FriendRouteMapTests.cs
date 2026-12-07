using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Validators;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Friends;

// The routes of lane BE-4 as MapFriendFeature maps them: every route once, SeekerOnly (AdminOnly on the social-hold route),
// no /buddies relationship route and no follow or discover route. GET and DELETE /admin/feedback are mapped by SocialAdminEndpoints and
// pinned AdminOnly there (SocialRouteGuardTests, SeekerRouteTable).
public class FriendRouteMapTests
{
    private static readonly (string Method, string Template, bool Admin)[] Contract =
    [
        ("GET", "/api/v1/friends", false),
        ("DELETE", "/api/v1/friends/{userId:guid}", false),
        ("GET", "/api/v1/friends/requests", false),
        ("POST", "/api/v1/friends/requests", false),
        ("POST", "/api/v1/friends/requests/{id:guid}/accept", false),
        ("POST", "/api/v1/friends/requests/{id:guid}/decline", false),
        ("DELETE", "/api/v1/friends/requests/{id:guid}", false),
        ("GET", "/api/v1/friends/quota", false),
        ("GET", "/api/v1/friends/explore", false),
        ("POST", "/api/v1/friends/find", false),
        ("POST", "/api/v1/users/{userId:guid}/block", false),
        ("POST", "/api/v1/users/{userId:guid}/unblock", false),
        ("GET", "/api/v1/users/me/blocks", false),
        ("POST", "/api/v1/users/{userId:guid}/report", false),
        ("GET", "/api/v1/report-reasons", false),
        ("GET", "/api/v1/users/{userId:guid}/block-context", false),
        ("PUT", "/api/v1/admin/users/{id:guid}/social-hold", true),
        ("GET", "/api/v1/social/profile-views", false),
        ("PUT", "/api/v1/social/me/event-city", false),
        ("PUT", "/api/v1/social/me/plus-badge", false),
        ("POST", "/api/v1/social/feedback", false),
    ];

    private sealed record Built(string Template, string[] Methods, IReadOnlyList<IAuthorizeData> Authorize);

    private static (WebApplication App, List<Built> Endpoints) Build()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = "Host=localhost;Database=test;Username=test;Password=test",
            ["Jwt:Key"] = "unit-test-signing-key-unit-test-signing-key",
        });
        builder.Services.AddApplicationServices(builder.Configuration);
        builder.Services.AddFriendServices();
        builder.Services.AddValidatorsFromAssemblyContaining<SendOtpRequestValidator>();
        var app = builder.Build();
        var built = new List<Built>();
        var root = app.MapGroup("");
        root.MapFriendFeature();
        ((IEndpointConventionBuilder)root).Finally(b =>
        {
            var route = (RouteEndpointBuilder)b;
            built.Add(new Built(
                "/" + route.RoutePattern.RawText!.Trim('/'),
                route.Metadata.OfType<IHttpMethodMetadata>().Last().HttpMethods.ToArray(),
                route.Metadata.OfType<IAuthorizeData>().ToList()));
        });
        _ = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).ToList();
        return (app, built);
    }

    [Fact]
    public async Task Every_route_is_mapped_once_with_its_policy()
    {
        var (app, endpoints) = Build();
        await using var _ = app;
        Assert.Equal(Contract.Length, endpoints.Count);
        foreach (var (method, template, admin) in Contract)
        {
            var e = Assert.Single(endpoints, x => x.Template == template && x.Methods.SequenceEqual([method]));
            Assert.NotEmpty(e.Authorize);
            Assert.Equal(admin, e.Authorize.Any(a => a.Policy == "AdminOnly"));
            // Person report reasons: every signed-in role (owners and drivers report travellers), no policy.
            if (template == "/api/v1/report-reasons") Assert.All(e.Authorize, a => Assert.Null(a.Policy));
            else if (!admin) Assert.Equal([AuthPolicies.SeekerOnly], e.Authorize.Select(a => a.Policy).ToList());
        }
    }

    [Fact]
    public async Task No_buddy_follow_or_discover_route_is_left()
    {
        var (app, endpoints) = Build();
        await using var _ = app;
        Assert.DoesNotContain(endpoints, e => e.Template.Contains("/buddies") || e.Template.Contains("follow")
            || e.Template.Contains("discover") || e.Template.Contains("buddy-hold") || e.Template.Contains("/seen")
            || e.Template.Contains("/summary"));
    }

    [Fact]
    public async Task Lane_services_resolve_and_join_the_job_participant_and_hosted_lists()
    {
        var (app, _) = Build();
        await using var __ = app;
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        Assert.NotNull(sp.GetRequiredService<FriendFindService>());
        Assert.NotNull(sp.GetRequiredService<FriendRequestService>());
        Assert.NotNull(sp.GetRequiredService<FriendListService>());
        Assert.NotNull(sp.GetRequiredService<FriendQuotaReader>());
        Assert.IsType<FriendGraph>(sp.GetRequiredService<IFriendGraph>());
        Assert.IsType<FriendRelationReader>(sp.GetRequiredService<IFriendRelationReader>());
        Assert.IsType<ReturningAccount>(sp.GetRequiredService<IReturningAccount>());
        Assert.IsType<ProfileViewRecorder>(sp.GetRequiredService<IProfileViewRecorder>());
        Assert.IsType<UserBlockService>(sp.GetRequiredService<IUserBlockService>());
        Assert.Contains(sp.GetServices<IBuddyFeatureJob>(), j => j is FriendRequestExpiryJob);
        Assert.Contains(sp.GetServices<IAccountDeletionParticipant>(), p => p is FriendAccountDeletion);
        Assert.Contains(sp.GetServices<IAccountDeletionParticipant>(), p => p is OutingDeletionParticipant);
        Assert.Contains(sp.GetServices<IUserBlockParticipant>(), p => p is OutingBlockParticipant);
    }
}
