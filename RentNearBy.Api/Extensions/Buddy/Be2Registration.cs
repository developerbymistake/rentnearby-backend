using Microsoft.Extensions.DependencyInjection.Extensions;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be2;

namespace RentNearBy.Api.Extensions.Buddy;

// Trip access and sharing hooks; the invite / member services and their /trips routes are OutingSocialExtensions.
public static class Be2Registration
{
    public static IServiceCollection AddBe2Sharing(this IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Scoped<ITripAccess, TripAccess>());
        services.Replace(ServiceDescriptor.Scoped<ITripSharingHooks, TripSharingHooks>());
        services.AddScoped<IUserBlockParticipant, TripInviteBlockParticipant>();
        services.AddScoped<IBuddyFeatureJob, TripInviteExpiryJob>();
        return services;
    }
}
