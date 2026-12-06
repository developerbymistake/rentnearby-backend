using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Core;

// Pure parts the outing core keeps: the delete guard, the compaction summary of a one-city outing, the seat SQL.
public class OutingCoreModelTests
{
    [Fact]
    public void Delete_needs_the_owner_alone()
    {
        Assert.Null(PostLockRules.DeleteRefusal(0));
        var refusal = PostLockRules.DeleteRefusal(3)!;
        Assert.Equal(SocialErrorTypes.RemoveMembersFirst, refusal.ErrorType);
        Assert.Equal(3, (int)refusal.Data.GetType().GetProperty("count")!.GetValue(refusal.Data)!);
    }

    [Fact]
    public void Compaction_summary_of_a_plan_lists_its_city_places_and_booked_stays()
    {
        var trip = TripBuilder.Plan().Build();
        var stays = new List<TripEnquiry>
        {
            new() { Id = Guid.NewGuid(), ListingName = "Lake View Homestay", CheckIn = trip.StartDate, CreatedAt = DateTime.UtcNow },
        };
        var summary = TripArchiveSummaryBuilder.Build(new TripArchiveInput(
            trip, ["Naina Devi Temple", "Snow View Point", "naina devi temple"], stays, true, 2, 3500));
        var city = Assert.Single(summary.Cities);
        Assert.Equal("Nainital", city.Name);
        Assert.Equal(2, city.Nights);
        Assert.Equal(2, city.SpotCount);
        Assert.Equal(["Lake View Homestay"], city.Stays);
        Assert.Equal(3, summary.DayCount);
        Assert.Equal(3, summary.MemberCount);
        Assert.True(summary.TaxiBooked);
        Assert.Equal(3500, summary.ExpensesTotal);
        Assert.True(TripArchive.Bytes(summary) <= TripArchive.MaxBytes);
    }

    [Fact]
    public void Compaction_summary_of_a_rough_plan_has_no_days()
    {
        var summary = TripArchiveSummaryBuilder.Build(new TripArchiveInput(TripBuilder.RoughPlan().Build(), [], [], false, 0, null));
        Assert.Null(summary.DayCount);
        Assert.Null(summary.SpotCount);
        Assert.Equal(1, summary.MemberCount);
        Assert.Null(summary.TaxiBooked);
    }

    [Fact]
    public void Seat_take_is_one_conditional_update_on_a_writable_row_and_stamps_the_sync_change_time()
    {
        Assert.Contains("\"MemberCount\" < t.\"Seats\"", OutingSeats.TakeSql);
        Assert.Contains(OutingSql.Writable("t"), OutingSeats.TakeSql);
        Assert.Contains("\"MemberCount\" > 0", OutingSeats.GiveBackSql);
        foreach (var sql in new[] { OutingSeats.TakeSql, OutingSeats.GiveBackSql, OutingSeats.GiveBackEachSql })
            Assert.Contains("\"UpdatedAt\" = now()", sql);
    }
}
