using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Api.Filters;

public static class LegacyPhotoGuard
{
    public static RouteHandlerBuilder LegacyPhotoGuarded(this RouteHandlerBuilder builder, string errorType)
        => builder.AddEndpointFilter(async (context, next) => await Refusal(context.HttpContext, errorType) ?? await next(context));

    internal static async Task<IResult?> Refusal(HttpContext http, string errorType)
        => SeekerGate.IsSeeker(http.User) && UsersHandlers.TryGetUserId(http.User, out var userId)
           && await http.RequestServices.GetRequiredService<UserPhotosService>().OwnsListAsync(userId, http.RequestAborted)
            ? SocialHttp.Error(errorType)
            : null;
}
