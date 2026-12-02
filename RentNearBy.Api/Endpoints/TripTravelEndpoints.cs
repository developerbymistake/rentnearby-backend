using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers;

namespace RentNearBy.Api.Endpoints;

// PUT /trips/{tripId}/travel (lane BE-6), mapped on the /api/v1/trips group. Seeker only; the owner check is in the SQL
// predicate of the handler (anyone else 404).
public static class TripTravelEndpoints
{
    public static RouteGroupBuilder MapTripTravelEndpoints(this RouteGroupBuilder trips)
    {
        trips.MapPut("/{tripId:guid}/travel", TripTravelHandlers.Put).SeekerOnly();
        return trips;
    }
}
