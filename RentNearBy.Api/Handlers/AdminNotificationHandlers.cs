using System.Security.Claims;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Interfaces;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class AdminNotificationHandlers
{
    public static async Task<IResult> RegisterToken(
        RegisterDeviceTokenRequest request,
        ClaimsPrincipal principal,
        IUnitOfWork unitOfWork)
    {
        if (string.IsNullOrWhiteSpace(request.Token))
            return BadRequestResponse("Token is required");

        if (!AdminAuthHandlers.TryGetAdminId(principal, out var adminId))
            return UnauthorizedResponse();

        await unitOfWork.AdminDeviceTokens.UpsertAsync(adminId, request.Token);
        await unitOfWork.SaveChangesAsync();

        return OkResponse(new { message = "Token registered" });
    }

    // DELETE /admin-auth/register-token?token=...: only this device's token, so the admin's other devices keep theirs.
    public static async Task<IResult> UnregisterToken(
        string? token,
        ClaimsPrincipal principal,
        IUnitOfWork unitOfWork)
    {
        if (string.IsNullOrWhiteSpace(token))
            return BadRequestResponse("Token is required");

        if (!AdminAuthHandlers.TryGetAdminId(principal, out var adminId))
            return UnauthorizedResponse();

        await unitOfWork.AdminDeviceTokens.DeleteAsync(adminId, token);
        return OkResponse(new { message = "Token removed" });
    }
}
