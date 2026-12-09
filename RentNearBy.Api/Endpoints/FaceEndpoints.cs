using RentNearBy.Api.Extensions;
using RentNearBy.Api.Filters;
using RentNearBy.Api.Handlers.Face;

namespace RentNearBy.Api.Endpoints;

public static class FaceEndpoints
{
    public static RouteGroupBuilder MapFaceEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/status", FaceHandlers.Status).SeekerOnly();
        group.MapPost("/sessions", FaceHandlers.StartSession).SeekerOnly().FaceSessionBodyLimited();
        group.MapPost("/sessions/{sessionId:guid}/frames", FaceHandlers.SubmitFrames).SeekerOnly().DisableAntiforgery().FaceFramesBodyLimited();
        group.MapGet("/checks/{checkId:guid}", FaceHandlers.Check).SeekerOnly();
        return group;
    }
}
