using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Notifications;

public class PushContractTests
{
    private static readonly Guid User = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Listing = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTime Now = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);

    private static OutboxPushPayload Push(
        string body = "B", string tag = "tag", DateTime? expires = null, IReadOnlyDictionary<string, string>? data = null,
        IReadOnlyList<string>? tokens = null)
        => new("k1", User, null, "T", body, "/outing", "{\"tripId\":\"1\"}", tag, 0, null, expires, data, TargetTokens: tokens);

    [Fact]
    public void A_normal_push_names_type_recipient_words_tag_key_and_route()
    {
        var wire = PushContract.Build(Push(tag: ""), User, NotificationTypes.TripMemberLeft, Now);

        Assert.Equal("trip_member_left", wire.Data["notification_type"]);
        Assert.Equal(User.ToString("D"), wire.Data["uid"]);
        Assert.Equal("T", wire.Data["title"]);
        Assert.Equal("B", wire.Data["body"]);
        Assert.Equal("k1", wire.Data["tag"]);
        Assert.Equal("k1", wire.Data["key"]);
        Assert.Equal("/outing", wire.Data["action_route"]);
        Assert.Equal("{\"tripId\":\"1\"}", wire.Data["action_args_json"]);
        Assert.False(wire.Data.ContainsKey("keep"));
        Assert.Null(wire.TimeToLive);
        Assert.Null(wire.CollapseKey);
        Assert.False(wire.Shortened);
    }

    [Fact]
    public void Extras_cannot_fake_the_recipient_or_keep()
    {
        var data = new Dictionary<string, string> { ["uid"] = "x", ["keep"] = "1", ["notification_type"] = "x", ["collapse"] = "1" };
        var wire = PushContract.Build(Push(data: data), User, NotificationTypes.TripPlanUpdated, Now);

        Assert.Equal(User.ToString("D"), wire.Data["uid"]);
        Assert.False(wire.Data.ContainsKey("keep"));
        Assert.Equal("trip_plan_updated", wire.Data["notification_type"]);
        Assert.Equal("tag", wire.CollapseKey);
    }

    [Fact]
    public void A_token_copy_sets_keep()
        => Assert.Equal("1", PushContract.Build(Push(tokens: ["t"]), User, NotificationTypes.RoleRequestApproved, Now).Data["keep"]);

    [Fact]
    public void A_ring_has_no_key_and_lives_until_it_expires()
    {
        var wire = PushContract.Build(Push(expires: Now.AddSeconds(45)), User, NotificationTypes.TaxiRequestRing, Now);

        Assert.False(wire.Data.ContainsKey("key"));
        Assert.Equal("2026-11-26T10:00:45Z", wire.Data["expiresAt"]);
        Assert.Equal("2026-11-26T10:00:00Z", wire.Data["sentAt"]);
        Assert.Equal(TimeSpan.FromSeconds(45), wire.TimeToLive);
    }

    [Theory]
    [InlineData(NotificationTypes.TaxiRequestRingEnded, 60)]
    [InlineData(NotificationTypes.StayEnquiryRingEnded, 60)]
    [InlineData(NotificationTypes.StayEnquiryRingMissed, 21600)]
    public void Ring_ends_keep_their_own_lifetime_and_carry_no_key(string type, int seconds)
    {
        var wire = PushContract.Build(Push(expires: Now.AddHours(20)), User, type, Now);

        Assert.False(wire.Data.ContainsKey("key"));
        Assert.Equal(TimeSpan.FromSeconds(seconds), wire.TimeToLive);
    }

    [Fact]
    public void An_expiring_push_lives_for_the_time_left()
        => Assert.Equal(TimeSpan.FromHours(1),
            PushContract.Build(Push(expires: Now.AddHours(1)), User, NotificationTypes.SocialTripChatMessage, Now).TimeToLive);

    [Fact]
    public void The_size_cap_cuts_the_body_and_keeps_the_routing_keys()
    {
        var wire = PushContract.Build(Push(body: new string('é', 4000)), User, NotificationTypes.Broadcast, Now);

        Assert.True(wire.Shortened);
        Assert.True(PushContract.Size(wire.Data) <= PushContract.MaxDataBytes);
        Assert.EndsWith("...", wire.Data["body"]);
        Assert.Equal("T", wire.Data["title"]);
        Assert.Equal("/outing", wire.Data["action_route"]);
        Assert.Equal("broadcast", wire.Data["notification_type"]);
    }

    [Fact]
    public void New_keys_fit_their_columns_and_differ()
    {
        var id = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var date = new DateOnly(2026, 12, 31);
        string[] keys =
        [
            InboxPushKeys.MemberLeft(id, id, Now), InboxPushKeys.PlanHiddenOwner(id, Now), InboxPushKeys.HostShared(id),
            InboxPushKeys.TravellerEve("StayEnquiry", id, date), InboxPushKeys.TravellerEve("TaxiBooking", id, date),
            InboxPushKeys.StayRemoved(id), InboxPushKeys.TaxiRemoved(id), InboxPushKeys.JobClosed(id), InboxPushKeys.JobRemoved(id),
            InboxPushKeys.Report(id, id), InboxPushKeys.Chat(id), InboxPushKeys.BroadcastPage(id, int.MaxValue),
        ];
        Assert.All(keys, k => Assert.True(k.Length <= 120, k));
        Assert.Equal(keys.Length, keys.Distinct().Count());

        // These are also TripPushLog keys (80 characters).
        string[] logKeys =
        [
            InboxPushKeys.ChangeNudge(id), InboxPushKeys.CounterNudge(id), InboxPushKeys.OfferLapsedOwner(id),
            InboxPushKeys.OfferLapsedTraveller(id), InboxPushKeys.HostShared(id),
        ];
        Assert.All(logKeys, k => Assert.True(k.Length <= 80, k));
    }

    [Fact]
    public void A_once_row_has_a_stable_id_and_its_push_points_at_it()
    {
        var spec = InboxPushCopy.StayRemoved(User, Listing);
        var payload = InboxPush.PayloadOf(spec);

        Assert.Equal(InboxPushKeys.RowId(spec.Key), payload.NotificationId);
        Assert.Equal(spec.Key, payload.Key);
        Assert.Equal(User, payload.UserId);
        Assert.Equal(NotificationTypes.StayRemovedByAdmin, payload.Kind);
        Assert.Equal("/my-stays", payload.Route);
        Assert.Null(payload.TargetTokens);
    }
}
