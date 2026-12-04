using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Buddy.Be1;

namespace RentNearBy.Api.Endpoints;

// Person safety (block, unblock, report, blocks list, block context), report reasons and the admin social hold.
// The friend relationship routes live in FriendEndpoints (/friends); the old /buddies relationship routes are gone.
public static class BuddyEndpoints
{
    public static RouteGroupBuilder MapPersonSafetyEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/{userId:guid}/block", UserBlockHandlers.Block).SeekerOnly();
        group.MapPost("/{userId:guid}/unblock", UserBlockHandlers.Unblock).SeekerOnly();
        group.MapPost("/{userId:guid}/report", UserReportHandlers.Report).SeekerOnly();
        group.MapGet("/me/blocks", UserBlockHandlers.MyBlocks).SeekerOnly();
        group.MapGet("/{userId:guid}/block-context", UserBlockHandlers.BlockContext).SeekerOnly();
        return group;
    }

    public static RouteGroupBuilder MapUserReportReasonEndpoints(this RouteGroupBuilder group)
    {
        // Every signed-in role: stay owners and drivers report a traveller too (the group itself carries no auth).
        group.MapGet("/", UserReportHandlers.Reasons).RequireAuthorization();
        return group;
    }

    public static RouteGroupBuilder MapAdminBuddyEndpoints(this RouteGroupBuilder group)
    {
        group.MapPut("/users/{id:guid}/social-hold", AdminBuddyHandlers.SetHold).RequireAuthorization("AdminOnly");
        return group;
    }
}
