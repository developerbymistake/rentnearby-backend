using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Buddy.Be2;

namespace RentNearBy.Api.Endpoints;

// Members, banned list, leave and invites of plans and events on the /api/v1/trips group. Literal segments "invites" do not
// clash with /{id:guid}.
public static class TripSharingEndpoints
{
    public static RouteGroupBuilder MapTripSharingEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/invites/{memberId:guid}", TripSharingHandlers.GetInvite).SeekerOnly();
        group.MapPost("/invites/{memberId:guid}/accept", TripSharingHandlers.AcceptInvite).SeekerOnly();
        group.MapPost("/invites/{memberId:guid}/decline", TripSharingHandlers.DeclineInvite).SeekerOnly();
        group.MapGet("/{id:guid}/members", TripSharingHandlers.Members).SeekerOnly();
        group.MapDelete("/{id:guid}/members/{userId:guid}", TripSharingHandlers.Remove).SeekerOnly();
        group.MapGet("/{id:guid}/members/{userId:guid}/expense-count", TripSharingHandlers.ExpenseCount).SeekerOnly();
        group.MapGet("/{id:guid}/banned", TripSharingHandlers.Banned).SeekerOnly();
        group.MapDelete("/{id:guid}/banned/{userId:guid}", TripSharingHandlers.Unban).SeekerOnly();
        group.MapGet("/{id:guid}/invite-candidates", TripSharingHandlers.InviteCandidates).SeekerOnly();
        group.MapPost("/{id:guid}/invites", TripSharingHandlers.Invite).SeekerOnly();
        group.MapDelete("/{id:guid}/invites/{userId:guid}", TripSharingHandlers.CancelInvite).SeekerOnly();
        group.MapPost("/{id:guid}/leave", TripSharingHandlers.Leave).SeekerOnly();
        return group;
    }
}
