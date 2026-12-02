using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Trips;

namespace RentNearBy.Api.Endpoints;

// GET /trips/feed on the /api/v1/trips group (its gate filters come from the group). Seeker only, per route.
public static class TripFeedEndpoints
{
    public static RouteGroupBuilder MapTripFeedEndpoints(this RouteGroupBuilder trips)
    {
        trips.MapGet("/feed", TripFeedHandlers.Feed).SeekerOnly();
        return trips;
    }
}
