using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Tests.Buddy;

public sealed class ExpenseRequestRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 10);

    [Fact]
    public void Expenses_open_on_the_start_day_and_a_rough_plan_stays_closed()
    {
        Assert.False(TripExpenseRules.IsOpen(null, Today));
        Assert.False(TripExpenseRules.IsOpen(Today.AddDays(1), Today));
        Assert.True(TripExpenseRules.IsOpen(Today, Today));
        Assert.True(TripExpenseRules.IsOpen(Today.AddDays(-3), Today));
    }

    [Theory]
    [InlineData("Tea  stall", "tea stall", true)]
    [InlineData("Dinner", "Dinner at Sakley's", true)]
    [InlineData("Dinner", "Taxi", false)]
    public void Similar_titles(string a, string b, bool similar)
        => Assert.Equal(similar, TripExpenseRules.SimilarTitle(a, b));

    [Fact]
    public void A_duplicate_is_the_same_day_amount_and_a_similar_title()
    {
        var others = new[] { new ExpenseMatchDto { Title = "Lunch", Amount = 400, DayNumber = 2 } };
        Assert.NotNull(TripExpenseRules.FindDuplicate(2, 400, "lunch", others));
        Assert.Null(TripExpenseRules.FindDuplicate(1, 400, "lunch", others));
        Assert.Null(TripExpenseRules.FindDuplicate(2, 401, "lunch", others));
        Assert.Null(TripExpenseRules.FindDuplicate(2, 400, "boat", others));
    }

    [Fact]
    public void The_start_date_shift_is_zero_without_both_dates()
    {
        Assert.Equal(2, TripExpenseRules.DayShift(Today, Today.AddDays(2)));
        Assert.Equal(-1, TripExpenseRules.DayShift(Today, Today.AddDays(-1)));
        Assert.Equal(0, TripExpenseRules.DayShift(null, Today));
        Assert.Equal(0, TripExpenseRules.DayShift(Today, null));
    }

    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Friend = Guid.NewGuid();

    private static TripExpenseRequest Stored(string mode, params SplitShare[] shares) => new()
    {
        Amount = 400, Title = "Lunch", Category = ExpenseCategories.Other, DayNumber = 2, SplitMode = mode,
        SharesJson = TripExpenseRules.SharesJson(shares), Status = ExpenseRequestStatuses.Waiting,
    };

    private static CleanExpenseInput Sent(string mode, Guid[]? sharers = null, SplitShare[]? shares = null)
        => new(400, "Lunch", ExpenseCategories.Other, 2, null, null, Me, mode, sharers ?? [], shares ?? [], null);

    [Fact]
    public void A_resent_request_with_the_same_content_is_a_replay()
    {
        var all = Stored(SplitModes.AllTravellers, new(Me, 200), new(Friend, 200));
        Assert.True(TripExpenseRules.SameRequest(all, Sent(SplitModes.AllTravellers, [Friend, Me])));
        Assert.True(TripExpenseRules.SameRequest(all, Sent(SplitModes.AllTravellers)));
        var custom = Stored(SplitModes.Custom, new(Me, 100), new(Friend, 300));
        Assert.True(TripExpenseRules.SameRequest(custom, Sent(SplitModes.Custom, shares: [new(Friend, 300), new(Me, 100)])));
    }

    [Fact]
    public void A_resent_request_that_was_edited_or_decided_is_not_a_replay()
    {
        var all = Stored(SplitModes.AllTravellers, new(Me, 200), new(Friend, 200));
        var same = Sent(SplitModes.AllTravellers, [Me, Friend]);
        Assert.False(TripExpenseRules.SameRequest(all, same with { Amount = 450 }));
        Assert.False(TripExpenseRules.SameRequest(all, same with { Title = "Dinner" }));
        Assert.False(TripExpenseRules.SameRequest(all, same with { Category = ExpenseCategories.Stay }));
        Assert.False(TripExpenseRules.SameRequest(all, same with { DayNumber = 3 }));
        Assert.False(TripExpenseRules.SameRequest(all, same with { Note = "cash" }));
        Assert.False(TripExpenseRules.SameRequest(all, same with { SplitMode = SplitModes.Chosen }));
        Assert.False(TripExpenseRules.SameRequest(all, same with { Sharers = [Me] }));
        var custom = Stored(SplitModes.Custom, new(Me, 100), new(Friend, 300));
        Assert.False(TripExpenseRules.SameRequest(custom, Sent(SplitModes.Custom, shares: [new(Me, 300), new(Friend, 100)])));
        foreach (var status in new[] { ExpenseRequestStatuses.Accepted, ExpenseRequestStatuses.Rejected, ExpenseRequestStatuses.Withdrawn })
        {
            all.Status = status;
            Assert.False(TripExpenseRules.SameRequest(all, same));
        }
    }

    [Fact]
    public void Owner_push_collapses_per_trip_and_window_and_a_rejection_is_per_request()
    {
        var owner = Guid.NewGuid();
        var trip = Guid.NewGuid();
        var now = new DateTime(2026, 12, 10, 8, 1, 0, DateTimeKind.Utc);
        var first = BuddyPushCopy.TripExpenseRequest(owner, trip, "Aman Rawat", now);
        var again = BuddyPushCopy.TripExpenseRequest(owner, trip, "Neha", now.AddMinutes(2));
        Assert.Equal(first.Key, again.Key);
        var rejected = BuddyPushCopy.TripExpenseRequestRejected(owner, Guid.NewGuid(), trip, "Aman Rawat");
        Assert.NotEqual(rejected.Key, first.Key);
    }

    [Fact]
    public void The_notice_kind_and_push_routes_are_the_travellers_requests_screen()
    {
        Assert.Contains(NoticeKinds.ExpenseRequests, NoticeKinds.All);
        Assert.DoesNotContain(NoticeKinds.ExpenseRequests, NoticeKinds.Owner);
        Assert.Contains(UserNotificationRoutes.TripExpenseRequests, TravellerOnly.PushRoutes);
        Assert.Equal(3, BuddyLimits.MaxWaitingRequests);
        Assert.Equal(120, BuddyLimits.RejectReasonMax);
    }
}
