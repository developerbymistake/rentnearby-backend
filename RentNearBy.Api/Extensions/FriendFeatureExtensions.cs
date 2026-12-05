using RentNearBy.Api.Endpoints;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Extensions;

// Lane BE-4: friends, person safety, profile extras and account safety. BE-7 calls AddFriendServices and MapFriendFeature
// (and removes the old Be1 / follow / discover registrations).
public static class FriendFeatureExtensions
{
    public static IServiceCollection AddFriendServices(this IServiceCollection services)
    {
        services.AddScoped<PlusPlans>();
        services.AddScoped<FriendRequestService>();
        services.AddScoped<FriendListService>();
        services.AddScoped<FriendFindService>();
        services.AddScoped<FriendQuotaReader>();
        services.AddScoped<IFriendGraph, FriendGraph>();
        services.AddScoped<IFriendRelationReader, FriendRelationReader>();
        services.AddScoped<IReturningAccount, ReturningAccount>();
        services.AddScoped<UserReportService>();
        services.AddScoped<IUserBlockService, UserBlockService>();
        services.AddScoped<IBuddyFeatureJob, FriendRequestExpiryJob>();
        services.AddScoped<IBuddyFeatureJob, FriendRequestsWaitingJob>();
        services.AddScoped<IBuddyFeatureJob, FriendPostJob>();
        services.AddScoped<IAccountDeletionParticipant, FriendAccountDeletion>();
        services.AddScoped<IAccountDeletionParticipant, OutingDeletionParticipant>();
        services.AddScoped<IUserBlockParticipant, OutingBlockParticipant>();

        services.AddSingleton<IProfileViewRecorder, ProfileViewRecorder>();
        services.AddScoped<ProfileViewReader>();
        services.AddHostedService<ProfileViewDrainJob>();
        services.AddScoped<FeedbackService>();
        return services;
    }

    public static IEndpointRouteBuilder MapFriendFeature(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/api/v1/friends").WithTags("Friends").MapFriendEndpoints();
        app.MapGroup("/api/v1/users").WithTags("Friends").MapPersonSafetyEndpoints();
        app.MapGroup("/api/v1/report-reasons").WithTags("Friends").MapUserReportReasonEndpoints();
        app.MapGroup("/api/v1/admin").WithTags("Friends").MapAdminBuddyEndpoints();
        app.MapGroup("/api/v1/social").WithTags("Social").MapProfileExtrasEndpoints();
        return app;
    }
}
