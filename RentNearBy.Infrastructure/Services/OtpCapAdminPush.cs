using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Infrastructure.Services;

public sealed class AdminPushOtpCapAlert(IServiceScopeFactory scopes, ILogger<AdminPushOtpCapAlert> logger) : IOtpCapAlert
{
    public const string NotificationType = "otp_cap";

    public static string Body(int percent, int max) => $"{percent}% of today's {max} codes for new numbers are used.";

    public void Raise(int percent, int max) => _ = Task.Run(() => SendAsync(percent, max));

    private async Task SendAsync(int percent, int max)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var fcm = scope.ServiceProvider.GetRequiredService<IFcmService>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var tokens = (await unitOfWork.AdminDeviceTokens.GetAllValidAsync()).Select(t => t.Token).ToList();
            await FaceReviewAdminPush.SendToAllAsync(tokens,
                t => fcm.SendAsync(t, "Login code limit", Body(percent, max), NotificationType),
                unitOfWork.AdminDeviceTokens.MarkInvalidAsync, logger);
            await unitOfWork.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning("otp.newnumber.cap.push.failed {Kind}", ex.GetType().Name);
        }
    }
}
