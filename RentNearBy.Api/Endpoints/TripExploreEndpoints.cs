using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Trips;

namespace RentNearBy.Api.Endpoints;

// Explore and What's Happening on the /api/v1/trips group (its gate filters come from the group). Seeker only, per route.
public static class TripExploreEndpoints
{
    public static RouteGroupBuilder MapTripExploreEndpoints(this RouteGroupBuilder trips)
    {
        trips.MapGet("/explore", TripExploreHandlers.Home).SeekerOnly();
        trips.MapGet("/next-up", TripExploreHandlers.NextUp).SeekerOnly();
        trips.MapGet("/destinations", TripExploreHandlers.Destinations).SeekerOnly();
        trips.MapGet("/happening", TripExploreHandlers.Happening).SeekerOnly();
        trips.MapGet("/people", TripPeopleHandlers.Going).SeekerOnly();
        trips.MapGet("/people/near", TripPeopleHandlers.Near).SeekerOnly();
        return trips;
    }
}
