using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Trips;

namespace RentNearBy.Api.Endpoints;

public static class TripEndpoints
{
    public static RouteGroupBuilder MapTripEndpoints(this RouteGroupBuilder group)
    {
        // Atlas catalog (kept): any signed-in role, except the spot list and supply (traveller pages).
        group.MapGet("/cities", TripHandlers.GetCities).RequireAuthorization();
        group.MapPost("/cities/nearest", TripHandlers.NearestCity).RequireAuthorization();
        group.MapPost("/cities/district", TripHandlers.DistrictCities).SeekerOnly();
        group.MapGet("/cities/version", TripHandlers.GetCitiesVersion).RequireAuthorization();
        group.MapGet("/cities/{cityKey:long}/spots", TripHandlers.GetCitySpots).SeekerOnly();
        group.MapGet("/cities/{cityKey:long}/spots/{spotId}", TripHandlers.GetCitySpot).RequireAuthorization();
        group.MapGet("/cities/{cityKey:long}/supply", TripHandlers.GetCitySupply).SeekerOnly();
        group.MapGet("/map-packs/{stateId:guid}/{version}", TripMapPackHandlers.GetMapPack).RequireAuthorization();

        // Plans and events.
        group.MapGet("/places/index", TripPlaceIndexHandlers.Index).RequireAuthorization(); // owner onboarding searches places too
        group.MapGet("/mine", TripItemHandlers.Mine).SeekerOnly();
        group.MapGet("/locked", TripItemHandlers.Locked).SeekerOnly();
        group.MapPost("/", TripItemHandlers.Create).SeekerOnly();
        group.MapGet("/{id:guid}", TripItemHandlers.GetById).SeekerOnly();
        group.MapPut("/{id:guid}", TripItemHandlers.Update).SeekerOnly();
        group.MapDelete("/{id:guid}", TripItemHandlers.Delete).SeekerOnly();
        group.MapGet("/{id:guid}/places", TripPlacesHandlers.Get).SeekerOnly();
        group.MapPut("/{id:guid}/places", TripPlacesHandlers.Put).SeekerOnly();

        // POST /{id}/complete stays in the trip execution table (TripLifecycleHandlers.Complete -> OutingService.CompleteAsync).
        group.MapTripExecutionEndpoints();

        return group;
    }
}
