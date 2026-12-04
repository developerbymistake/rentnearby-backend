using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Trips;

// The host nudge is data-only like every push, so the app draws its Reply and Not available buttons in the background too.
public class FcmHostNudgeMessageTests
{
    private static readonly Guid Host = Guid.Parse("00000000-0000-0000-0000-0000000000a7");
    private static readonly DateTime Now = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private const string NudgeArgs = "{\"enquiryId\":\"e1\",\"bucket\":\"New\",\"waitingHours\":2,\"actions\":[\"reply\",\"notAvailable\"]}";

    private static FirebaseAdmin.Messaging.Message Build(string route, string args)
    {
        var payload = new OutboxPushPayload("n1", Host, null, "1 traveller waiting", "Waiting 2 h.", route, args, "n1",
            Kind: NotificationTypes.TripReminder);
        var wire = PushContract.Build(payload, Host, NotificationTypes.TripReminder, Now);
        return FcmService.ToMessage(new FcmMessageSpec("tok", payload.Title, payload.Body, wire.Data, "n1", wire.CollapseKey, wire.TimeToLive));
    }

    [Fact]
    public void The_host_nudge_is_data_only_with_title_body_route_and_actions_in_data()
    {
        var message = Build(UserNotificationRoutes.StayEnquiries, NudgeArgs);

        Assert.Null(message.Notification);
        Assert.Null(message.Android.Notification);
        Assert.Equal("1 traveller waiting", message.Data["title"]);
        Assert.Equal("Waiting 2 h.", message.Data["body"]);
        Assert.Equal("trip_reminder", message.Data["notification_type"]);
        Assert.Equal(UserNotificationRoutes.StayEnquiries, message.Data["action_route"]);
        Assert.Equal(NudgeArgs, message.Data["action_args_json"]);
    }

    [Fact]
    public void Other_reminders_have_the_same_shape()
    {
        var message = Build("/my-enquiries", "{\"enquiryId\":\"e1\"}");

        Assert.Null(message.Notification);
        Assert.Null(message.Android.Notification);
        Assert.Equal("/my-enquiries", message.Data["action_route"]);
    }
}
