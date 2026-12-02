using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Extensions;

// Lane BE-3: Seeker limits, the create guard, the lock reconcile and its facts. The write gate is the endpoint filter
// OutingWriteGateFilter: the route map puts it on every /api/v1/trips group (ApiRouteMap, Be2, Be3, Be4, taxi requests).
public static class OutingLimitsExtensions
{
    public static IServiceCollection AddOutingLimitsServices(this IServiceCollection services)
    {
        services.AddScoped<SeekerPlanInputs>();
        services.AddScoped<IOutingLimitFacts, OutingLimitFacts>();
        services.AddScoped<SeekerLimitsService>();
        services.AddScoped<ISeekerLimits>(sp => sp.GetRequiredService<SeekerLimitsService>());
        services.AddScoped<IOutingLimitGuard, OutingLimitGuard>();
        services.AddScoped<OutingLockReconcile>();
        services.AddScoped<IOutingLockReconcile>(sp => sp.GetRequiredService<OutingLockReconcile>());
        return services;
    }

    // Every /trips group calls this once (five groups; a group without it leaves a locked outing writable).
    public static RouteGroupBuilder WithOutingWriteGate(this RouteGroupBuilder group)
    {
        group.AddEndpointFilter<RentNearBy.Api.Filters.OutingWriteGateFilter>();
        return group;
    }
}
