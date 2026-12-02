using RentNearBy.Api.Handlers;

namespace RentNearBy.Api.Endpoints;

public static class EdgeEndpoints
{
    public const string AdminLoginOtpRoute = "/login/otp";

    // Group /api/v1/admin-auth: step 2 of the admin login (step 1 is the existing /login).
    public static RouteGroupBuilder MapEdgeEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost(AdminLoginOtpRoute, AdminAuthHandlers.AdminLoginOtp);
        return group;
    }
}
