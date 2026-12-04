using RentNearBy.Core.Models.Outings;
using RentNearBy.Tests.TaxiRequests;

namespace RentNearBy.Tests.Trips;

// When the 15 and 7 day pushes go out: IST days, the 09:00 to 12:00 run, "next morning" and the claims. Fixed dates only.
public class TripHeadsUpRulesTests
{
    private static readonly DateOnly Today = new(2026, 11, 12);
    private const string D15 = NotificationTypes.TripStartsIn15Days, D7 = NotificationTypes.TripStartsIn7Days;

    // One run each morning from the day after the trip was made (made = days left on that day) down to the start.
    // Returns (days left, type) of every run that would send when something is missing.
    private static List<(int DaysLeft, string Type)> Mornings(int made, int firstRunAt = int.MaxValue)
    {
        var sent = new List<(int, string)>();
        bool first = false, second = false;
        for (var daysLeft = made - 1; daysLeft >= 0; daysLeft--)
        {
            if (daysLeft > firstRunAt) continue;
            var step = TripHeadsUpRules.OwnerStep(daysLeft, first, second);
            first |= step.ClaimFirst;
            second |= step.ClaimSecond;
            if (step.Type is { } type) sent.Add((daysLeft, type));
        }
        return sent;
    }

    [Fact]
    public void A_trip_made_early_gets_15_and_7() => Assert.Equal([(15, D15), (7, D7)], Mornings(40));

    [Fact]
    public void HeadsUp_created_inside_window() => Assert.Equal([(9, D15)], Mornings(10));

    [Fact]
    public void HeadsUp_created_at_six_days() => Assert.Equal([(5, D15)], Mornings(6));

    [Fact]
    public void Created_with_twelve_days_gets_both_days_apart() => Assert.Equal([(11, D15), (7, D7)], Mornings(12));

    [Fact]
    public void Created_with_eleven_days_keeps_them_three_apart() => Assert.Equal([(10, D15), (7, D7)], Mornings(11));

    [Theory]
    [InlineData(5)]
    [InlineData(3)]
    [InlineData(1)]
    public void Created_with_five_days_or_less_gets_neither(int made) => Assert.Empty(Mornings(made));

    [Fact]
    public void A_server_down_catches_up_with_the_real_days_and_drops_below_five()
    {
        Assert.Equal([(8, D15)], Mornings(40, firstRunAt: 8));
        Assert.Equal([(5, D15)], Mornings(40, firstRunAt: 5));
        Assert.Empty(Mornings(40, firstRunAt: 4));
    }

    [Fact]
    public void The_seven_day_step_is_once()
    {
        Assert.Equal(HeadsUpStep.Nothing, TripHeadsUpRules.OwnerStep(6, true, true));
        Assert.Equal(new HeadsUpStep(false, true, D7), TripHeadsUpRules.OwnerStep(6, true, false));
        Assert.Equal(HeadsUpStep.Nothing, TripHeadsUpRules.OwnerStep(8, true, false));
        Assert.Equal(HeadsUpStep.Nothing, TripHeadsUpRules.OwnerStep(16, false, false));
    }

    [Fact]
    public void HeadsUpRules_ist()
    {
        Assert.False(TripHeadsUpRules.InHours(IstTime.AtUtc(Today, 8, 59)));
        Assert.True(TripHeadsUpRules.InHours(IstTime.AtUtc(Today, 9)));
        Assert.True(TripHeadsUpRules.InHours(IstTime.AtUtc(Today, 11, 59)));
        Assert.False(TripHeadsUpRules.InHours(IstTime.AtUtc(Today, 12)));
        // 00:00 IST is already the new day: start - 15 counts from then.
        Assert.Equal(Today.AddDays(15), TripHeadsUpRules.ToDate(IstTime.TodayIst(IstTime.IstMidnightUtc(Today))));
        Assert.Equal(Today.AddDays(5), TripHeadsUpRules.FromDate(Today));
        Assert.Equal(Today.AddDays(7), TripHeadsUpRules.SecondDate(Today));
        // Made at 23:59 IST yesterday is due today; made at 00:01 IST today waits for tomorrow.
        Assert.True(IstTime.IstMidnightUtc(Today).AddMinutes(-1) < TripHeadsUpRules.CreatedBeforeUtc(Today));
        Assert.False(IstTime.IstMidnightUtc(Today).AddMinutes(1) < TripHeadsUpRules.CreatedBeforeUtc(Today));
    }

    [Fact]
    public void Keys_carry_the_date_so_a_moved_date_arms_again()
    {
        var trip = Guid.Parse("33333333-3333-4333-8333-333333333333");
        Assert.Equal($"d15:{trip}:20261112", TripHeadsUpRules.FirstKey(trip, Today));
        Assert.Equal($"d15m:{trip}:20261112", TripHeadsUpRules.MembersKey(trip, Today));
        Assert.Equal($"d7:{trip}:20261112", TripHeadsUpRules.SecondKey(trip, Today));
        Assert.NotEqual(TripHeadsUpRules.FirstKey(trip, Today), TripHeadsUpRules.FirstKey(trip, Today.AddDays(1)));
        Assert.True(TripHeadsUpRules.MembersKey(trip, Today).Length <= 80);
    }

    [Fact]
    public void New_types_are_traveller_pushes_that_open_the_trip()
    {
        Assert.Equal("trip_starts_in_15_days", NotificationTypes.ToWireValue(D15));
        Assert.Equal("trip_starts_in_7_days", NotificationTypes.ToWireValue(D7));
        Assert.True(TravellerOnly.IsTravellerPush(D15, null));
        Assert.True(TravellerOnly.IsTravellerPush(D7, null));
        var n = TripReminderNotifications.HeadsUp(Guid.NewGuid(), Guid.Parse("33333333-3333-4333-8333-333333333333"), D15, "t", "b");
        Assert.Equal(UserNotificationRoutes.TripPlan, n.ActionRoute);
        Assert.Equal("{\"tripId\":\"33333333-3333-4333-8333-333333333333\"}", n.ActionArgumentsJson);
    }

    // The pass runs after the date reminders, behind the bookings switch, and writes claim, row and push in one transaction.
    [Fact]
    public void The_pass_goes_through_the_outbox_in_one_transaction()
    {
        var timer = TaxiSource.Read("RentNearBy.Infrastructure", "Services", "TripTimerService.cs");
        var gate = timer.IndexOf("await reader.IsEnabledAsync()", StringComparison.Ordinal);
        var dates = timer.IndexOf("(\"dates\", DateReminderPassAsync)", StringComparison.Ordinal);
        var heads = timer.IndexOf("(\"heads\", HeadsUpPassAsync)", StringComparison.Ordinal);
        Assert.True(gate > 0 && dates > gate && heads > dates);

        var runner = TaxiSource.Read("RentNearBy.Infrastructure", "Services", "TripHeadsUpRunner.cs");
        var begin = runner.IndexOf("BeginTransactionAsync", StringComparison.Ordinal);
        var claim = runner.IndexOf("TripPushLogs.TryInsertAsync", StringComparison.Ordinal);
        var stage = runner.IndexOf("InboxPush.Stage(db, row, nowUtc, expiresAtUtc: expires)", StringComparison.Ordinal);
        var commit = runner.IndexOf("tx.CommitAsync", StringComparison.Ordinal);
        Assert.True(begin > 0 && claim > begin && stage > claim && commit > stage);
        Assert.DoesNotContain("IRabbitMqPublisher", runner);
        Assert.Contains("t.\"CreatedAt\" < @createdBefore", runner);
        Assert.Contains("\"HiddenByAdminAt\" IS NULL", runner);
    }
}
