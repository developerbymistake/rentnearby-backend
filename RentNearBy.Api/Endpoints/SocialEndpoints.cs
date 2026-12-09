using RentNearBy.Api.Filters;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Social;

namespace RentNearBy.Api.Endpoints;

// Bakhli social (CONTRACT_SOCIAL section 2). Every route SeekerOnly per route, except onboarding (any logged-in role).
public static class SocialEndpoints
{
    public static RouteGroupBuilder MapSocialEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/me", ProfileHandlers.GetMe).SeekerOnly().ExpiresPlanOnRead();
        group.MapPut("/me/onboarding", ProfileHandlers.Onboard).RequireAuthorization();
        group.MapPut("/me/profile", ProfileHandlers.UpdateProfile).SeekerOnly();
        group.MapPut("/me/privacy", ProfileHandlers.UpdatePrivacy).SeekerOnly();
        group.MapPut("/me/area", ProfileHandlers.UpdateArea).SeekerOnly();
        group.MapPost("/me/guidelines", ProfileHandlers.AcceptGuidelines).SeekerOnly();
        group.MapGet("/travellers/{userId:guid}", ProfileHandlers.GetTraveller).SeekerOnly();

        group.MapGet("/chat/rooms", SocialChatHandlers.Rooms).SeekerOnly();
        group.MapGet("/chat/sync", SocialChatSyncHandlers.Sync).SeekerOnly();
        group.MapPost("/chat/telemetry", SocialChatTelemetryHandlers.Ingest).SeekerOnly();
        group.MapGet("/chat/with/{userId:guid}", SocialChatHandlers.WithUser).SeekerOnly();
        group.MapGet("/chat/trip/{tripId:guid}", SocialChatHandlers.TripRoom).SeekerOnly();
        group.MapGet("/chat/rooms/{roomId:guid}", SocialChatHandlers.Room).SeekerOnly();
        group.MapPost("/chat/rooms", SocialChatHandlers.Start).SeekerOnly();
        group.MapGet("/chat/rooms/{roomId:guid}/messages", SocialChatHandlers.Messages).SeekerOnly();
        group.MapPost("/chat/rooms/{roomId:guid}/messages", SocialChatHandlers.Send).SeekerOnly();
        group.MapPost("/chat/rooms/{roomId:guid}/read", SocialChatHandlers.Read).SeekerOnly();
        group.MapPut("/chat/rooms/{roomId:guid}/send-mode", SocialChatHandlers.SendMode).SeekerOnly();
        group.MapDelete("/chat/rooms/{roomId:guid}", SocialChatHandlers.Delete).SeekerOnly();

        group.MapGet("/official-chat/messages", OfficialChatHandlers.Messages).SeekerOnly();
        group.MapPut("/official-chat/read", OfficialChatHandlers.Read).SeekerOnly();
        group.MapPut("/official-chat/mute", OfficialChatHandlers.Mute).SeekerOnly();

        group.MapPost("/reports", SocialReportHandlers.Report).SeekerOnly();
        return group;
    }
}
