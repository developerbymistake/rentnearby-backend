using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Endpoints;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Extensions;

// Simple plans and events: the social services, every outing lane's registration (once each), the hub filter and the
// /api/v1/social routes.
public static class SocialFeatureExtensions
{
    public static IServiceCollection AddSocialFeature(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOutingCoreServices(configuration);
        services.AddOutingLimitsServices();
        services.AddOutingOpsServices(configuration);
        services.AddFriendServices();
        services.AddOutingSocialServices();
        services.AddOutingTravelServices();

        services.AddScoped<ISocialChatSync, SocialChatSync>();
        services.AddScoped<SocialProfileService>();
        services.AddScoped<INameChangeGate, NameChangeGate>();
        services.AddScoped<IUserBlockParticipant, SocialBlockParticipant>();
        services.AddScoped<IAccountDeletionParticipant, SocialDeletionParticipant>();
        services.AddScoped<IBuddyFeatureJob, NearbyDigestJob>();
        services.AddScoped<IBuddyFeatureJob, ProfileViewsDailyJob>();

        services.AddSingleton<HubConnectionRegistry>();
        services.AddSingleton<IHubSessionRevoker, HubSessionRevoker>();
        services.AddSingleton<SocialHubFilter>();
        services.AddSignalR(o => o.AddFilter<SocialHubFilter>());
        return services;
    }

    public static IEndpointRouteBuilder MapSocialFeature(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/api/v1/social").WithTags("Social").MapSocialEndpoints();
        app.MapGroup("/api/v1/admin").WithTags("SocialAdmin").MapSocialAdminEndpoints();
        app.MapFriendFeature();
        app.MapOutingSocialFeature();
        return app;
    }
}
