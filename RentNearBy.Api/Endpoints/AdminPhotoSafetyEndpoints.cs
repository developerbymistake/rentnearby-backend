using RentNearBy.Api.Handlers;

namespace RentNearBy.Api.Endpoints;

// The unsafe photo check setting for the admin app. Mapped inside the /api/v1/admin group.
public static class AdminPhotoSafetyEndpoints
{
    public static RouteGroupBuilder MapAdminPhotoSafetyEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/photo-safety", AdminPhotoSafetyHandlers.Get).RequireAuthorization("AdminOnly");
        group.MapPut("/photo-safety", AdminPhotoSafetyHandlers.Update).RequireAuthorization("AdminOnly");
        return group;
    }
}
