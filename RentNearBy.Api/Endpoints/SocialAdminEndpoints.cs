using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Handlers.Trips;

namespace RentNearBy.Api.Endpoints;

// Social and outing admin routes, AdminOnly per route (mapped on the /api/v1/admin group). Hide and unhide
// replace the old post removal route.
public static class SocialAdminEndpoints
{
    public static RouteGroupBuilder MapSocialAdminEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/reports/{id:guid}/snapshot", SocialAdminHandlers.Snapshot).RequireAuthorization("AdminOnly");
        group.MapPost("/trips/{id:guid}/hide", SocialAdminHandlers.Hide).RequireAuthorization("AdminOnly");
        group.MapPost("/trips/{id:guid}/unhide", SocialAdminHandlers.Unhide).RequireAuthorization("AdminOnly");
        group.MapGet("/outings/health", OutingHealthHandler.Health).RequireAuthorization("AdminOnly");
        group.MapGet("/feedback", SocialAdminHandlers.Feedback).RequireAuthorization("AdminOnly");
        group.MapDelete("/feedback", SocialAdminHandlers.ClearFeedback).RequireAuthorization("AdminOnly");
        group.MapPut("/users/{id:guid}/identity", SocialAdminHandlers.SetIdentity).RequireAuthorization("AdminOnly");
        group.MapPost("/official-chat/messages", OfficialChatAdminHandlers.Send).RequireAuthorization("AdminOnly");
        group.MapDelete("/official-chat/messages/{id:guid}", OfficialChatAdminHandlers.Delete).RequireAuthorization("AdminOnly");
        group.MapGet("/official-chat/messages", OfficialChatAdminHandlers.History).RequireAuthorization("AdminOnly");
        group.MapGet("/official-chat/welcome", OfficialChatAdminHandlers.Welcome).RequireAuthorization("AdminOnly");
        group.MapPut("/official-chat/welcome", OfficialChatAdminHandlers.EditWelcome).RequireAuthorization("AdminOnly");
        return group;
    }
}
