using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Friends;

namespace RentNearBy.Api.Endpoints;

// Group /api/v1/friends (06 section 3.4). Every route SeekerOnly, per route.
public static class FriendEndpoints
{
    public static RouteGroupBuilder MapFriendEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/", FriendHandlers.GetFriends).SeekerOnly();
        group.MapDelete("/{userId:guid}", FriendHandlers.Remove).SeekerOnly();
        group.MapGet("/requests", FriendHandlers.GetRequests).SeekerOnly();
        group.MapPost("/requests", FriendHandlers.SendRequest).SeekerOnly();
        group.MapPost("/requests/{id:guid}/accept", FriendHandlers.Accept).SeekerOnly();
        group.MapPost("/requests/{id:guid}/decline", FriendHandlers.Decline).SeekerOnly();
        group.MapDelete("/requests/{id:guid}", FriendHandlers.Cancel).SeekerOnly();
        group.MapGet("/quota", FriendHandlers.Quota).SeekerOnly();
        group.MapGet("/explore", FriendHandlers.Explore).SeekerOnly();
        group.MapPost("/find", FriendHandlers.Find).SeekerOnly();
        return group;
    }
}
