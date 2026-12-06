using RentNearBy.Api.Handlers;

namespace RentNearBy.Api.Endpoints;

public static class ChatEndpoints
{
    public static RouteGroupBuilder MapChatEndpoints(this RouteGroupBuilder group)
    {

        group.MapPost("/users/{userId:guid}/block", ChatHandlers.BlockUser).RequireAuthorization();
        group.MapPost("/users/{userId:guid}/unblock", ChatHandlers.UnblockUser).RequireAuthorization();

        return group;
    }
}
