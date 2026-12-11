using System.Security.Claims;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.Interfaces;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Filters;

// /locations/context: 60 calls per minute per signed-in caller (each address lookup can reach the geocoder).
public class LocationContextLimitFilter : IEndpointFilter
{
    public const int MaxPerWindow = 60;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static string Key(Guid userId) => $"locations:context:{userId}";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!UsersHandlers.TryGetUserId(http.User, out var userId))
            return UnauthorizedResponse();

        var limit = await http.RequestServices.GetRequiredService<IRateLimitService>().CheckAsync(Key(userId), MaxPerWindow, Window);
        if (!limit.IsAllowed)
        {
            http.Response.Headers["Retry-After"] = ((int)Math.Ceiling(limit.RetryAfter!.Value.TotalSeconds)).ToString();
            return TooManyRequestsResponse(http);
        }

        return await next(context);
    }
}
