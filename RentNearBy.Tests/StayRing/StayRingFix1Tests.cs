using FirebaseAdmin.Messaging;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.StayRing;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.StayRing;

namespace RentNearBy.Tests.StayRing;

// FIX-1 (2026-12-02): the stay ring must reach the phone exactly like the taxi ring. Root cause: a system-drawn "new enquiry" push
// went out next to the data-only ring; the taxi ring is sent alone. F:/Dhasu/Buddy_resume/trip_simple/FIX_RING_ANALYSIS.md.
public class StayRingFix1Tests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Owner = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    private static Dictionary<string, string> StayRing(DateTime expires)
    {
        var data = StayRingPayload.Build(
            new StayRingSnapshot(Guid.NewGuid(), "Priya Sharma", "Pine View", new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 14), 2, 0, 1, 4000, "new"),
            expires, Now, Owner);
        data["expiresAt"] = TaxiRingPayload.Instant(expires);
        return data;
    }

    private static Dictionary<string, string> TaxiRing(DateTime expires) => new()
    {
        ["notification_type"] = NotificationTypes.ToWireValue(NotificationTypes.TaxiRequestRing),
        ["kind"] = "taxi_ring",
        ["v"] = "1",
        ["offerId"] = Guid.NewGuid().ToString("D"),
        ["expiresAt"] = TaxiRingPayload.Instant(expires),
    };

    [Fact]
    public void Stay_ring_fcm_message_has_the_taxi_ring_shape()
    {
        var expires = Now.AddSeconds(StayRingRules.RingSeconds);
        var stay = Wire(NotificationTypes.StayEnquiryRing, StayRing(expires), expires);
        var taxi = Wire(NotificationTypes.TaxiRequestRing, TaxiRing(expires), expires);
        foreach (var m in new[] { stay, taxi })
        {
            Assert.Null(m.Notification);
            Assert.Null(m.Android.Notification);
            Assert.Null(m.Android.CollapseKey);
            Assert.Equal(Priority.High, m.Android.Priority);
            Assert.Equal(TimeSpan.FromSeconds(StayRingRules.RingSeconds), m.Android.TimeToLive);
        }
        Assert.Equal("stay_ring", stay.Data["kind"]);
        Assert.Equal("1", stay.Data["v"]);
        Assert.Equal(Owner.ToString("D"), stay.Data[StayRingPayload.OwnerUserIdKey]);
    }

    // The old second push was drawn by the system and always won the race with the ring. Now nothing is: the app draws every push.
    [Fact]
    public void No_push_is_system_drawn_not_even_the_new_enquiry_one()
    {
        var m = Wire(NotificationTypes.TripEnquiryReceived, new Dictionary<string, string>(), null);
        Assert.Null(m.Notification);
        Assert.Null(m.Android.Notification);
    }

    private static FirebaseAdmin.Messaging.Message Wire(string type, Dictionary<string, string> data, DateTime? expires)
    {
        var payload = new OutboxPushPayload("k", Owner, null, "t", "b", null, null, "tag", 0, type, expires, data);
        var wire = PushContract.Build(payload, Owner, type, Now);
        return FcmService.ToMessage(new FcmMessageSpec("tok", "t", "b", wire.Data, "tag", wire.CollapseKey, wire.TimeToLive));
    }

    [Theory]
    [InlineData(false, false, 300, 3600, true)]
    [InlineData(false, false, 300, 300, false)]
    [InlineData(false, false, 120, 120, false)]
    [InlineData(true, true, 300, 3600, true)]
    // V-TS-2: the missed ring was already sent (nothing moved): the "updated nights" push must go out.
    [InlineData(true, false, 300, 3600, false)]
    // V-TS-2: the ring window reaches the enquiry expiry: no missed ring exists for the re-ring.
    [InlineData(true, false, 120, 120, false)]
    public void Ring_alone_only_when_a_fallback_exists_or_the_owner_already_knows(bool again, bool missedMoved, int ringSeconds, int enquirySeconds, bool alone)
        => Assert.Equal(alone, StayRingWriter.RingsAlone(again, missedMoved, Now.AddSeconds(ringSeconds), Now.AddSeconds(enquirySeconds)));

    [Fact]
    public void Ring_window_matches_the_taxi_ring()
    {
        Assert.Equal(TaxiDispatchRules.RingSeconds, StayRingRules.RingSeconds);
        Assert.Equal(StayRingRules.RingSeconds, (int)(StayRingRules.RingExpiresAt(Now, Now.AddDays(1)) - Now).TotalSeconds);
    }
}
