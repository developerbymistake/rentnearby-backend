using RentNearBy.Api.Endpoints;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Api.Extensions;

// Lane BE-1 services (outing core: create, read, edit, delete, complete, places, access, seats, venue refs) and routes.
// Called once by the DI composition and the route map (BE-7). The routes are the /trips group of TripEndpoints.
public static class OutingFeatureExtensions
{
    public static IServiceCollection AddOutingCoreServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IOutingAccess, OutingAccessGate>();
        services.AddScoped<IOutingSeats, OutingSeats>();
        services.AddScoped<IOutingPlacesReader, OutingPlacesReader>();
        services.AddSingleton<OutingPlaceRef>();
        services.AddSingleton<IPlaceRefs>(sp => sp.GetRequiredService<OutingPlaceRef>());
        services.AddScoped<EventCityRule>();
        services.AddScoped<OutingReader>();
        services.AddScoped<OutingService>();
        services.AddScoped<OutingPlacesService>();
        services.AddHttpClient<PhotonPlaceVerifier>(c =>
        {
            c.BaseAddress = new Uri(configuration[PhotonPlaceVerifier.ConfigKey] ?? PhotonPlaceVerifier.DefaultBaseUrl);
            c.Timeout = PhotonPlaceVerifier.Timeout + TimeSpan.FromSeconds(1);
        });
        return services;
    }

    public static RouteGroupBuilder MapOutingCoreEndpoints(this RouteGroupBuilder trips) => trips.MapTripEndpoints();
}
