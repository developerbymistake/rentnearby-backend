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

    // The newest check already told about; a restart tells once more.
    private DateTime _announced = DateTime.MinValue;

    public static bool ShouldPush(int waiting) => waiting > 0;

    public static bool IsNews(DateTime? newest, DateTime announced) => newest is { } at && at > announced;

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
        var newest = (await db.Database.SqlQueryRaw<DateTime?>(FaceStageSql.NewestWaitingSql).ToListAsync(ct)).FirstOrDefault();
        if (!IsNews(newest, _announced)) return false;
        var interval = TimeSpan.FromSeconds(Math.Max(options.Value.AdminPushMinIntervalSeconds, 1));
        if (!(await sp.GetRequiredService<IRateLimitService>().CheckAsync(ThrottleKey, 1, interval)).IsAllowed) return false;

        var fcm = sp.GetRequiredService<IFcmService>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var wire = NotificationTypes.ToWireValue(NotificationTypes.FaceReviewWaiting);
        var destination = new NotificationDestination(AdminNotificationRoutes.FaceReviews);
        var body = FaceNoticeCopy.AdminBody(waiting);
        var tokens = (await unitOfWork.AdminDeviceTokens.GetAllValidAsync()).Select(t => t.Token).ToList();
        var sent = await SendToAllAsync(tokens, t => fcm.SendAsync(t, FaceNoticeCopy.AdminTitle, body, wire, destination), unitOfWork.AdminDeviceTokens.MarkInvalidAsync, logger);
        await unitOfWork.SaveChangesAsync();
        _announced = Announced(_announced, newest!.Value, sent);
        return sent > 0;
    }

    // How many sends succeeded. A false answer is a dead token; a throw is a failure that leaves the token alone.
    public static async Task<int> SendToAllAsync(IReadOnlyList<string> tokens, Func<string, Task<bool>> send, Func<string, Task> markInvalid, ILogger logger)
    {
        var sent = 0;
        foreach (var token in tokens)
        {
            try
            {
                if (await send(token)) sent++;
                else await markInvalid(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("face.adminpush.send.failed {Kind}", ex.GetType().Name);
            }
        }
        return sent;
    }

    // With nothing delivered the check stays news, so a later tick tries again (still one try per throttle interval).
    public static DateTime Announced(DateTime announced, DateTime newest, int sent) => sent > 0 ? newest : announced;
}
