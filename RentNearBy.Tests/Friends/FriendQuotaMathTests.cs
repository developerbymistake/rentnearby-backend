using RentNearBy.Core.Models.Friends;

namespace RentNearBy.Tests.Friends;

// The exact "available again" times (06 D5): daily = oldest counted send + 24 h, waiting = the oldest waiting expiry.
public class FriendQuotaMathTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 6, 15, 0, DateTimeKind.Utc);

    [Fact]
    public void Under_the_cap_is_available_now()
        => Assert.Null(FriendRules.DailyAvailableAt(1, 2, Now.AddHours(-3), Now));

    [Fact]
    public void At_the_cap_the_next_slot_opens_24_hours_after_the_oldest_counted_send()
        => Assert.Equal(new DateTime(2026, 12, 2, 17, 44, 0, DateTimeKind.Utc),
            FriendRules.DailyAvailableAt(2, 2, new DateTime(2026, 12, 1, 17, 44, 0, DateTimeKind.Utc), Now));

    [Fact]
    public void A_window_that_already_passed_is_available_now()
        => Assert.Null(FriendRules.DailyAvailableAt(2, 2, Now.AddHours(-25), Now));

    [Fact]
    public void Plus_cap_is_the_same_math_with_ten()
    {
        Assert.Null(FriendRules.DailyAvailableAt(9, 10, Now.AddHours(-20), Now));
        Assert.Equal(Now.AddHours(4), FriendRules.DailyAvailableAt(10, 10, Now.AddHours(-20), Now));
    }

    [Fact]
    public void Waiting_frees_when_the_oldest_waiting_request_ends()
    {
        var oldest = Now.AddDays(8);
        Assert.Null(FriendRules.WaitingFreesAt(FriendLimits.MaxWaitingSent - 1, oldest));
        Assert.Equal(oldest, FriendRules.WaitingFreesAt(FriendLimits.MaxWaitingSent, oldest));
    }

    [Fact]
    public void Numbers_are_pinned()
    {
        Assert.Equal(20, FriendLimits.MaxWaitingSent);
        Assert.Equal(100, FriendLimits.MaxPendingReceived);
        Assert.Equal(500, FriendLimits.MaxFriends);
        Assert.Equal(5, FriendLimits.RequestPushesPerHour);
        Assert.Equal(TimeSpan.FromDays(14), FriendLimits.RequestExpiry);
        Assert.Equal(TimeSpan.FromDays(30), FriendLimits.ResendCooldown);
    }
}
