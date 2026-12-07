using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Rides.Fix;

// A ride with a booked stay completes by the sweep only after its check-out day (OutingCompletionSweep.NotHeldSql), so the strict
// rule counts it there; an owner completing it on the check-out day itself still counts it (<=). Plan and event stays keep the
// strict rule. Counted once per row (CompletionCountedAt).
public class RideHostCountTests
{
    private static readonly DateOnly Day = new(2027, 1, 10);

    [Fact]
    public void The_sweep_completes_a_held_ride_the_day_after_its_stay_checks_out()
    {
        var checkOut = TripStayDates.StayEnd(OutingKinds.Ride, Day, null);
        var endsAt = OutingClock.EndsAtEvent(IstTime.IstMidnightUtc(Day).AddHours(8));
        var heldUntil = endsAt.AddDays(OutingLimits.RideStayNights);
        Assert.Equal(checkOut, OutingClock.EventDate(endsAt));
        Assert.Equal(checkOut!.Value.AddDays(1), OutingClock.EventDate(heldUntil));
        Assert.True(checkOut < OutingClock.EventDate(heldUntil));
    }

    [Theory]
    [InlineData(nameof(TripCompletionCounter.HostsSql))]
    [InlineData(nameof(TripCompletionCounter.HostsBatchSql))]
    public void Host_statements_count_a_ride_stay_on_its_check_out_day(string name)
    {
        var sql = (string)typeof(TripCompletionCounter).GetField(name,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        Assert.Contains("(e.\"CheckOut\" < @today OR (t.\"Kind\" = @ride AND e.\"CheckOut\" <= @today))", sql);
        Assert.Contains("\"CompletionCountedAt\" IS NULL", sql);
        Assert.DoesNotContain("{", sql);
    }

    [Fact]
    public void Both_host_calls_bind_the_ride_kind()
    {
        var src = File.ReadAllText(Path.Combine(RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root(),
            "RentNearBy.Infrastructure", "Services", "TripCompletionCounter.cs"));
        Assert.Equal(2, src.Split("Text(\"ride\", RentNearBy.Core.Models.Outings.OutingKinds.Ride)").Length - 1);
    }
}
