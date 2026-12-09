using Microsoft.AspNetCore.Mvc;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Api.Filters;

// The frames request is capped before the form is bound (request-size metadata): frames + meta + multipart overhead.
public static class FaceBodyLimit
{
    public static RouteHandlerBuilder FaceFramesBodyLimited(this RouteHandlerBuilder builder)
        => builder.WithMetadata(new RequestSizeLimitAttribute(FaceBodyLimits.MaxRequestBytes));

    public static RouteHandlerBuilder FaceSessionBodyLimited(this RouteHandlerBuilder builder)
        => builder.WithMetadata(new RequestSizeLimitAttribute(FaceBodyLimits.SessionBodyBytes));
}
