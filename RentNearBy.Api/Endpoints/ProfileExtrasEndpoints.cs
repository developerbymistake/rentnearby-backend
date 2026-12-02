using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Social;

namespace RentNearBy.Api.Endpoints;

// Profile extras of lane BE-4 under /api/v1/social (profile views, event city, Plus badge, feedback) and the admin feedback list.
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
