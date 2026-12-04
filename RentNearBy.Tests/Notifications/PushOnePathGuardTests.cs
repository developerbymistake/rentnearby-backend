using System.Text.RegularExpressions;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Notifications;

// Every push of the user app goes through the outbox and FcmService.ToMessage; logout and admin unregister rules.
public class PushOnePathGuardTests
{
    private static string Root => CompletionCounterGuardTests.Root();

    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([Root, .. parts]));

    private static IEnumerable<(string Name, string Text)> Sources()
        => new[] { "RentNearBy.Api", "RentNearBy.Core", "RentNearBy.Infrastructure" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(Root, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !Regex.IsMatch(f, @"[\\/](bin|obj|Migrations)[\\/]"))
            .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

    [Fact]
    public void Nothing_publishes_to_the_removed_queues()
    {
        foreach (var (name, text) in Sources())
        {
            foreach (var queue in new[] { "\"notification.push\"", "\"chat.message.push\"", "\"broadcast.notification\"" })
                Assert.False(text.Contains(queue, StringComparison.Ordinal), $"{name} {queue}");
        }
    }

    // SendAsync / DirectMessage draw a system notification: admin-app senders only.
    [Fact]
    public void Only_admin_senders_use_the_direct_fcm_call()
    {
        string[] admin =
        [
            "FcmService.cs", "ReportFiledWorkerService.cs", "GoLiveRequestedWorkerService.cs", "RoleRequestedWorkerService.cs",
            "StayJobPostedAdminWorkerService.cs", "PlanPurchaseAdminWorkerService.cs",
        ];
        var direct = new Regex(@"(?i)fcm(Service)?\??\.(SendAsync|SendToTopicAsync|DirectMessage)\(|FirebaseMessaging\.DefaultInstance");
        foreach (var (name, text) in Sources())
            if (!admin.Contains(name)) Assert.False(direct.IsMatch(text), name);
        Assert.DoesNotContain("DeviceTokens.", Src("RentNearBy.Infrastructure", "Services", "ReportFiledWorkerService.cs").Replace("AdminDeviceTokens.", ""));
    }

    // The app repeats a logout: only the call that revoked the session may remove the tokens and end the sockets.
    [Fact]
    public void Logout_removes_tokens_only_when_it_revoked_the_session()
    {
        var src = Src("RentNearBy.Api", "Handlers", "AuthHandlers.cs");
        var logout = src[src.IndexOf("public static async Task<IResult> Logout(", StringComparison.Ordinal)..];
        Assert.Contains(".Where(s => s.Id == sessionId && s.UserId == userId && s.IsActive)", logout);
        Assert.Contains("if (revoked) await DeviceTokenCleanup.DeleteAllAsync(db, userId);", logout);
        Assert.Contains("if (revoked && hubSessions != null)", logout);
    }

    [Fact]
    public void Admin_unregister_removes_one_device_only()
    {
        var repo = Src("RentNearBy.Infrastructure", "Repositories", "AdminDeviceTokenRepository.cs");
        Assert.Contains(".Where(d => d.AdminId == adminId && d.Token == token)", repo);
        Assert.DoesNotContain("DeleteByAdminIdAsync", repo);
        Assert.Contains("return BadRequestResponse(\"Token is required\");", Src("RentNearBy.Api", "Handlers", "AdminNotificationHandlers.cs"));
    }

    // Each of these used to publish to the broker after its commit; now the row and its push are staged together.
    [Theory]
    [InlineData("RentNearBy.Api/Handlers/AdminRoleHandlers.cs")]
    [InlineData("RentNearBy.Api/Handlers/AdminStayHandlers.cs")]
    [InlineData("RentNearBy.Api/Handlers/AdminTaxiHandlers.cs")]
    [InlineData("RentNearBy.Api/Handlers/AdminUserPhotoHandlers.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/PlanExpiryOnRead.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/PlanLifecycleService.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/PlanPurchaseService.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/PlayBillingSyncService.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/PlayEntitlementApplier.cs")]
    public void Inbox_rows_that_push_are_staged_through_the_outbox(string file)
    {
        var src = Src(file.Split('/'));
        Assert.Contains("InboxPush.Stage(db, ", src);
        Assert.DoesNotContain("NotificationEvents.Add(", src);
    }

    [Theory]
    [InlineData("StayHandlers.cs")]
    [InlineData("TaxiHandlers.cs")]
    public void The_owner_report_notice_is_written_with_the_report(string file)
    {
        var src = Src("RentNearBy.Api", "Handlers", file);
        var staged = src.IndexOf("InboxPush.Stage(db, notice.ToEvent(report.CreatedAt)", StringComparison.Ordinal);
        Assert.True(staged > 0);
        var save = src.IndexOf("await unitOfWork.SaveChangesAsync();", staged, StringComparison.Ordinal);
        Assert.True(save > staged);
        Assert.Contains("if (isFirstPending)", src);
    }

    [Fact]
    public void Every_chat_send_stages_its_push_before_the_save()
    {
        var src = Src("RentNearBy.Api", "Handlers", "ChatHandlers.cs");
        Assert.Equal(4, Regex.Matches(src, @"await StageChatPushAsync\(outbox, db,[^\n]*\r?\n\r?\n\s*try").Count);
        Assert.Equal(4, Regex.Matches(src, @"outbox\.Wake\(\);").Count);
    }

    // Taxi festival rows were dropped by the app: their route has no festivalId, so the dates were never added.
    [Fact]
    public void A_taxi_festival_notice_carries_the_festival_dates()
    {
        var row = new NoticeReader.Row
        {
            Id = Guid.NewGuid(), Kind = NoticeKinds.FestivalReminder, TripId = Guid.NewGuid(), ViewerRoleId = UserRoles.TaxiDriverId,
            RefDateFrom = new DateOnly(2027, 1, 14), RefDateTo = new DateOnly(2027, 1, 16),
        };
        var dto = NoticeReader.ToDto(row);

        Assert.Equal(UserNotificationRoutes.TaxiRoutesAndFares, dto.Route);
        Assert.Equal("routes", dto.Args["section"]);
        Assert.Equal("2027-01-14", dto.Args["dateFrom"]);
        Assert.Equal("2027-01-16", dto.Args["dateTo"]);
    }
}
