using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Social;

namespace RentNearBy.Api.Endpoints;

// Profile extras of lane BE-4 under /api/v1/social (profile views, event city, Plus badge, feedback) (the admin feedback routes are in SocialAdminEndpoints).
public static class ProfileExtrasEndpoints
{
    public static RouteGroupBuilder MapProfileExtrasEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/profile-views", ProfileViewHandlers.List).SeekerOnly();
        group.MapPut("/me/event-city", EventCityHandlers.SetEventCity).SeekerOnly();
        group.MapPut("/me/plus-badge", EventCityHandlers.SetPlusBadge).SeekerOnly();
        group.MapPost("/feedback", FeedbackHandlers.Send).SeekerOnly();
        return group;
    }

}
