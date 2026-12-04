using System.Reflection;
using System.Text.Json;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Notifications;

// What the app and the other senders read of every InboxPushCopy factory, and the shape of the one-statement write.
public class InboxPushCopyTests
{
    private static readonly Guid User = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Entity = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTime Now = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Day = new(2026, 11, 27);

    private static InboxPushSpec[] All() =>
    [
        InboxPushCopy.MemberLeft(User, Entity, Entity, OutingKinds.Plan, "Asha Rao", Now),
        InboxPushCopy.PlanHiddenOwner(User, Entity, OutingKinds.Event, Now),
        InboxPushCopy.HostShared(User, Entity, "Lake View", TripMyBuckets.Booked),
        InboxPushCopy.CheckInTomorrow(User, "StayEnquiry", Entity, Day, "Lake View"),
        InboxPushCopy.RideTomorrow(User, "TaxiBooking", Entity, Day, "Kathgodam", Entity, taxiBooking: true),
        InboxPushCopy.StayRemoved(User, Entity),
        InboxPushCopy.TaxiRemoved(User, Entity),
        InboxPushCopy.JobClosed(User, Entity, "Cook"),
        InboxPushCopy.JobRemoved(User, Entity, null),
        InboxPushCopy.ListingReported(User, Entity, Entity, ListingKinds.Stay, "Lake View", "Spam"),
    ];

    [Fact]
    public void Every_copy_has_a_wire_value_a_known_route_json_args_and_a_short_key()
    {
        var routes = new[] { typeof(UserNotificationRoutes), typeof(OutingRoutes) }
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToHashSet();

        foreach (var spec in All())
        {
            Assert.NotEqual(spec.Type, NotificationTypes.ToWireValue(spec.Type));
            Assert.Contains(spec.Route!, routes);
            using var args = JsonDocument.Parse(spec.ArgsJson!);
            Assert.Equal(JsonValueKind.Object, args.RootElement.ValueKind);
            Assert.True(spec.Key.Length <= 120, spec.Key);
            Assert.Equal(User, spec.UserId);
        }
    }

    [Fact]
    public void The_host_share_push_carries_no_number()
    {
        var spec = InboxPushCopy.HostShared(User, Entity, "Lake View", TripMyBuckets.Booked);

        Assert.False((spec.Title + spec.Body).Any(char.IsDigit));
    }

    [Theory]
    [InlineData(false, true, "/notifications")]
    [InlineData(true, true, "/trip-taxi-status")]
    [InlineData(true, false, "/trip-plan")]
    public void A_ride_reminder_opens_the_right_page(bool hasTrip, bool taxiBooking, string route)
    {
        var spec = InboxPushCopy.RideTomorrow(User, "TaxiBooking", Entity, Day, null, hasTrip ? Entity : null, taxiBooking);

        Assert.Equal(route, spec.Route);
        Assert.Equal(hasTrip ? $"{{\"tripId\":\"{Entity}\"}}" : "{}", spec.ArgsJson);
    }

    [Fact]
    public void A_push_is_written_only_with_a_new_inbox_row_of_an_existing_user()
    {
        var sql = InboxPush.WriteOnceSql;

        Assert.Contains("WHERE EXISTS (SELECT 1 FROM \"Users\" x WHERE x.\"Id\" = u.user_id)", sql);
        Assert.Contains("ON CONFLICT (\"Id\") DO NOTHING", sql);
        Assert.Contains("RETURNING \"Id\")", sql);
        Assert.Contains("FROM n JOIN u ON u.id = n.\"Id\"", sql);
        Assert.Contains("ON CONFLICT (\"Key\") DO NOTHING", sql);
    }
}
