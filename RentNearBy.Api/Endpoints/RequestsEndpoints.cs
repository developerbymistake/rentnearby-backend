using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Buddy.Be2;

namespace RentNearBy.Api.Endpoints;

// GET /api/v1/requests/inbox (friend, join and invite rows waiting for the caller). No separate count route: the three
// numbers ride in /social/me.counts.
public static class RequestsEndpoints
{
    public static RouteGroupBuilder MapRequestsEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/inbox", TripSharingHandlers.Inbox).SeekerOnly();
        return group;
    }

    // PUT /api/v1/social/chat/rooms/{roomId}/mute, on the /api/v1/social group.
    public static RouteGroupBuilder MapChatMuteEndpoint(this RouteGroupBuilder group)
    {
        group.MapPut("/chat/rooms/{roomId:guid}/mute", TripSharingHandlers.ChatMute).SeekerOnly();
        return group;
    }
}
