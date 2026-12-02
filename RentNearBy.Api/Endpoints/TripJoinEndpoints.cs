using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Trips;

namespace RentNearBy.Api.Endpoints;

// Join requests on the /api/v1/trips group (the group carries TripPlannerGateFilter and the outing write gate).
public static class TripJoinEndpoints
{
    public static RouteGroupBuilder MapTripJoinEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/{id:guid}/join-requests", TripJoinHandlers.Send).SeekerOnly();
        group.MapDelete("/{id:guid}/join-requests/mine", TripJoinHandlers.CancelMine).SeekerOnly();
        group.MapGet("/{id:guid}/join-requests", TripJoinHandlers.List).SeekerOnly();
        group.MapPost("/join-requests/{requestId:guid}/accept", TripJoinHandlers.Accept).SeekerOnly();
        group.MapPost("/join-requests/{requestId:guid}/decline", TripJoinHandlers.Decline).SeekerOnly();

        group.MapGet("/{id:guid}/invite-link", TripInviteLinkHandlers.Get).SeekerOnly();
        group.MapPost("/{id:guid}/invite-link/rotate", TripInviteLinkHandlers.Rotate).SeekerOnly();
        group.MapPost("/invite-links/preview", TripInviteLinkHandlers.Preview).SeekerOnly();
        group.MapPost("/invite-links/redeem", TripInviteLinkHandlers.Redeem).SeekerOnly();
        return group;
    }
}
