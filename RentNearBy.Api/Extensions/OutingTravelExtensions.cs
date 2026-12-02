using RentNearBy.Api.Endpoints;

namespace RentNearBy.Api.Extensions;

// Lane BE-6 (taxi and stay on dates): the travel details route. The taxi request and stay enquiry services keep their
// existing registrations (TaxiRequestServiceCollectionExtensions, trip execution); the new constructor seams they read
// (IOutingPlacesReader, ISeekerLimits) are registered by the outing core and the limits lanes. Called once by BE-7.
public static class OutingTravelExtensions
{
    public static IServiceCollection AddOutingTravelServices(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapOutingTravelEndpoints(this RouteGroupBuilder trips) => trips.MapTripTravelEndpoints();
}
