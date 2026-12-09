using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public sealed class FaceReviewAdminPush(IServiceScopeFactory scopes, IOptions<FaceOptions> options, ILogger<FaceReviewAdminPush> logger) : BackgroundService
{
    public const string ThrottleKey = "face:adminpush";
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    public static bool ShouldPush(int waiting) => waiting > 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var face = options.Value;
        if (!face.Enabled || !FaceRoles.RunsApi(face.Role)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("face.adminpush.failed {Kind}", ex.GetType().Name);
            }
            try
            {
                await Task.Delay(Poll, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // True when a push was sent. The throttle is taken only when there is something to report.
    public async Task<bool> TickAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var waiting = (await db.Database.SqlQueryRaw<int>(FaceStageSql.WaitingCountSql).ToListAsync(ct)).FirstOrDefault();
        if (!ShouldPush(waiting)) return false;
        var interval = TimeSpan.FromSeconds(Math.Max(options.Value.AdminPushMinIntervalSeconds, 1));
        if (!(await sp.GetRequiredService<IRateLimitService>().CheckAsync(ThrottleKey, 1, interval)).IsAllowed) return false;

        var fcm = sp.GetRequiredService<IFcmService>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var wire = NotificationTypes.ToWireValue(NotificationTypes.FaceReviewWaiting);
        var destination = new NotificationDestination(AdminNotificationRoutes.FaceReviews);
        var body = FaceNoticeCopy.AdminBody(waiting);
        foreach (var token in (await unitOfWork.AdminDeviceTokens.GetAllValidAsync()).ToList())
        {
            try
            {
                if (!await fcm.SendAsync(token.Token, FaceNoticeCopy.AdminTitle, body, wire, destination)) await unitOfWork.AdminDeviceTokens.MarkInvalidAsync(token.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("face.adminpush.send.failed {Kind}", ex.GetType().Name);
            }
        }
        await unitOfWork.SaveChangesAsync();
        return true;
    }
}
