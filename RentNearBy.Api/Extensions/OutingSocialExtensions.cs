using RentNearBy.Api.Endpoints;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Requests;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Extensions;

// Lane BE-5: join requests, invites and the invite link, members and the banned list, the plan chat, notices, the requests
// inbox, live hints and the queued hub flush. BE-7 calls AddOutingSocialServices and MapOutingSocialFeature, and removes the
// old registrations they replace (JoinRequestService, JoinRequestExpiryJob, ISocialRealtime -> SocialHubEvents, the Be2
// TripViewerReader / TripSharedListReader / ITripAccess lines, the /social join-request routes).
public static class OutingSocialExtensions
{
    public static IServiceCollection AddOutingSocialServices(this IServiceCollection services)
    {
        services.AddScoped<OutingJoinService>();
        services.AddScoped<OutingInviteLinkService>();
        services.AddScoped<TripInviteService>();
        services.AddScoped<TripMemberService>();
        services.AddScoped<RequestsInboxReader>();
        services.AddScoped<IOutingNotices, OutingNotices>();
        services.AddScoped<ITripGroupChat, TripGroupChat>();
        services.AddScoped<IDirectTextQuota, DirectTextQuota>();
        services.AddScoped<SocialChatService>();
        services.AddScoped<ISocialChatService>(sp => sp.GetRequiredService<SocialChatService>());
        services.AddScoped<SocialAfterCommit>();
        services.AddScoped<IBuddyFeatureJob, OutingJoinExpiryJob>();
        services.AddScoped<IBuddyFeatureJob, ChatExpiryPurgeJob>();

        services.AddHostedService<ChatPushSweepJob>();
        services.AddSingleton<LiveHintGate>();
        services.AddSingleton<Services.BuddyLiveHints>();
        services.AddSingleton<IBuddyLiveHints>(sp => sp.GetRequiredService<Services.BuddyLiveHints>());
        services.AddHostedService(sp => sp.GetRequiredService<Services.BuddyLiveHints>());
        services.AddSingleton<SocialHubEvents>();
        services.AddSingleton<SocialFlushQueue>();
        services.AddSingleton<ISocialRealtime>(sp => sp.GetRequiredService<SocialFlushQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<SocialFlushQueue>());
        return services;
    }

    // The /trips groups get the outing write gate here as on every /trips group.
    public static IEndpointRouteBuilder MapOutingSocialFeature(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/api/v1/trips").WithTags("Trips")
            .AddEndpointFilter<Filters.TripPlannerGateFilter>()
            .WithOutingWriteGate()
            .MapTripJoinEndpoints()
            .MapTripSharingEndpoints();
        app.MapGroup("/api/v1/requests").WithTags("Requests").MapRequestsEndpoints();
        app.MapGroup("/api/v1/social").WithTags("Social").MapChatMuteEndpoint();
        return app;
    }
}
