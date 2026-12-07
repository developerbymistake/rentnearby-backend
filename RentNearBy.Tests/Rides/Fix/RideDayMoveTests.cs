using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Rides.Fix;

// Fixer lane: a ride's start time edit that moves its IST day closes the open stay asks of the old night (plan date edit rule),
// and the plan lock of a time edit is read again under the trip row lock.
public class RideDayMoveTests
{
    private static readonly DateOnly Day = new(2026, 12, 20);

    [Fact]
    public void The_ride_night_is_inside_its_own_window_and_outside_a_moved_one()
    {
        var checkOut = Day.AddDays(OutingLimits.RideStayNights);
        Assert.False(TripDateRules.OutsideWindow(Day, Day.AddDays(OutingLimits.RideStayNights), Day, checkOut));
        var moved = Day.AddDays(2);
        Assert.True(TripDateRules.OutsideWindow(moved, moved.AddDays(OutingLimits.RideStayNights), Day, checkOut));
        // One day earlier: the old night (Day -> Day+1) is past the new leaving day.
        var earlier = Day.AddDays(-1);
        Assert.True(TripDateRules.OutsideWindow(earlier, earlier.AddDays(OutingLimits.RideStayNights), Day, checkOut));
    }

    [Fact]
    public void The_host_push_says_the_trip_dates_changed()
    {
        var e = new TripEnquiry
        {
            Id = Guid.NewGuid(), TripId = Guid.NewGuid(), Kind = TripEnquiryKinds.Stay, ListingName = "Lake View Stay",
            CheckIn = Day, CheckOut = Day.AddDays(1), IsUrgent = true,
        };
        var n = TripNotifications.TripEnquiryClosedByDateChange(e, new TripPushContext(Guid.NewGuid(), "Rahul", "Lake View Stay", null));
        Assert.Equal(NotificationTypes.TripTravellerCancelled, n.Type);
        Assert.Equal("Urgent · Enquiry closed", n.Title);
        Assert.StartsWith("Rahul changed the trip dates. ", n.Body);
        Assert.EndsWith(" is no longer needed.", n.Body);

        var nameless = TripNotifications.TripEnquiryClosedByDateChange(e, new TripPushContext(Guid.NewGuid(), "  ", "Lake View Stay", null));
        Assert.StartsWith("The guest changed the trip dates.", nameless.Body);
    }

    [Fact]
    public void The_plan_date_edit_and_the_ride_day_move_send_the_same_push()
    {
        var api = Source("RentNearBy.Api", "Handlers", "TripEnquiryHandlers.cs");
        Assert.Contains("=> TripNotifications.TripEnquiryClosedByDateChange(e, ctx);", api);
    }

    [Fact]
    public void A_time_edit_reads_the_plan_lock_again_under_the_trip_row_lock_and_closes_asks_of_a_moved_ride_day()
    {
        var update = Method(Source("RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"), "public async Task<OutingResult<OutingPageDto>> UpdateAsync(");
        var tx = update.IndexOf("BeginTransactionAsync(ct)", StringComparison.Ordinal);
        var rowLock = update.IndexOf("OwnRowAsync(me, tripId, lockRow: true, ct)", StringComparison.Ordinal);
        var lockNow = update.IndexOf("TripPlanLockReader.ReadAsync(db, tripId, ct)", rowLock, StringComparison.Ordinal);
        var edit = update.IndexOf("SqlQueryRaw<int>(EditSql", StringComparison.Ordinal);
        Assert.True(tx > 0 && rowLock > tx && lockNow > rowLock && edit > lockNow,
            "The trip row lock and the second plan lock read run inside the transaction, before the edit");
        Assert.Contains("lockedOwn.Kind == OutingKinds.Ride && newDay != lockedOwn.StartDate", update);

        var close = update.IndexOf("closure.OnTripDatesMovedAsync(tripId, me, day, day.AddDays(OutingLimits.RideStayNights))", StringComparison.Ordinal);
        var commit = update.IndexOf("await tx.CommitAsync(ct);", StringComparison.Ordinal);
        var after = update.IndexOf("await closure.AfterCommitAsync(stayPushes);", StringComparison.Ordinal);
        Assert.True(close > edit && commit > close && after > commit, "Asks close in the edit transaction; posts and pushes go after commit");
    }

    [Fact]
    public void The_closure_closes_only_unconfirmed_stay_asks_outside_the_new_window()
    {
        var body = Method(Source("RentNearBy.Infrastructure", "Services", "TripEnquiryClosure.cs"), "public async Task<IReadOnlyList<TripClosurePush>> OnTripDatesMovedAsync(");
        Assert.Contains("x.Kind == TripEnquiryKinds.Stay && TripEnquiryStatuses.Withdrawable.Contains(x.Status)", body);
        Assert.Contains("TripDateRules.OutsideWindow(start, end, x.CheckIn, x.CheckOut)", body);
        Assert.Contains("e.Status = TripEnquiryStatuses.Closed;", body);
        Assert.Contains("e.FailReason = TripCloseReasons.TripDatesChanged;", body);
        Assert.Contains("TripSystemLines.TripDatesChanged", body);
        Assert.Contains("TripNotifications.TripEnquiryClosedByDateChange", body);
        Assert.Contains("await db.SaveChangesAsync();", body);
    }

    private static string Method(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source[start..(i + 1)];
        }
        return source[start..];
    }

    private static string Source(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }
}
