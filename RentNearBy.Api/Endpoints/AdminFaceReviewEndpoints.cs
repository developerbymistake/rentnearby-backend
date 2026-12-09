using RentNearBy.Api.Handlers;

namespace RentNearBy.Api.Endpoints;

// Photo-check review for the admin app (spec section 4, Admin). Every route is AdminOnly. Mapped inside the /api/v1/admin group.
public static class AdminFaceReviewEndpoints
{
    public static RouteGroupBuilder MapAdminFaceReviewEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/face-checks", AdminFaceReviewHandlers.List).RequireAuthorization("AdminOnly");
        group.MapGet("/face-checks/{id:guid}", AdminFaceReviewHandlers.Detail).RequireAuthorization("AdminOnly");
        group.MapPut("/face-checks/{id:guid}/approve", AdminFaceReviewHandlers.Approve).RequireAuthorization("AdminOnly");
        group.MapPut("/face-checks/{id:guid}/reject", AdminFaceReviewHandlers.Reject).RequireAuthorization("AdminOnly");
        group.MapPut("/face-checks/{id:guid}/retake", AdminFaceReviewHandlers.Retake).RequireAuthorization("AdminOnly");
        group.MapPut("/face-checks/{id:guid}/duplicate-dismiss", AdminFaceReviewHandlers.DismissDuplicate).RequireAuthorization("AdminOnly");
        group.MapGet("/users/{id:guid}/face", AdminFaceReviewHandlers.UserFace).RequireAuthorization("AdminOnly");
        group.MapGet("/users/{id:guid}/face/selfie", AdminFaceReviewHandlers.Selfie).RequireAuthorization("AdminOnly");
        group.MapPut("/users/{id:guid}/face/reset", AdminFaceReviewHandlers.Reset).RequireAuthorization("AdminOnly");
        return group;
    }
}
