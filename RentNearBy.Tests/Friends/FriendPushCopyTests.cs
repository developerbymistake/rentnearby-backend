using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Friends;

// Push copy names at most the actor's first name; the request push coalesces to 5 per receiver per hour.
public class FriendPushCopyTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Request_push_names_the_first_name_only()
    {
        var p = FriendPushCopy.RequestReceived(Guid.NewGuid(), "Aman Rawat", Now);
        Assert.Equal("Aman wants to be your friend.", p.Body);
        Assert.DoesNotContain("Rawat", p.Title + p.Body);
        Assert.Equal(NotificationTypes.FriendRequestReceived, p.PushKind);
    }

    [Fact]
    public void No_username()
    {
        var p = FriendPushCopy.RequestReceived(Guid.NewGuid(), "Aman", Now);
        var a = FriendPushCopy.RequestAccepted(Guid.NewGuid(), Guid.NewGuid(), "Neha Bisht");
        Assert.DoesNotContain("Bakhli#", p.Title + p.Body + p.ArgsJson);
        Assert.DoesNotContain("Bakhli#", a.Title + a.Body + a.ArgsJson);
        Assert.Equal("Neha is now your friend.", a.Body);
    }

    [Fact]
    public void Request_pushes_share_one_key_inside_a_12_minute_bucket_so_at_most_5_an_hour()
    {
        var to = Guid.NewGuid();
        var keys = Enumerable.Range(0, 60).Select(m => FriendPushCopy.RequestReceived(to, "A", Now.AddMinutes(m)).Key).Distinct().ToList();
        Assert.Equal(FriendLimits.RequestPushesPerHour, keys.Count);
        Assert.Equal(OutingPushKeys.FriendRequest(to, Now), FriendPushCopy.RequestReceived(to, "A", Now).Key);
    }

    [Fact]
    public void Accept_push_is_once_per_request()
    {
        var id = Guid.NewGuid();
        Assert.Equal(FriendPushCopy.RequestAccepted(Guid.NewGuid(), id, "A").Key, FriendPushCopy.RequestAccepted(Guid.NewGuid(), id, "B").Key);
    }

    [Fact]
    public void Profile_view_push_has_no_name_and_one_key_a_day()
    {
        var me = Guid.NewGuid();
        var day = new DateOnly(2026, 12, 2);
        var p = FriendPushCopy.ProfileViewed(me, day);
        Assert.Equal("Someone viewed your profile.", p.Body);
        Assert.Equal(FriendPushCopy.ProfileViewed(me, day).Key, p.Key);
        Assert.NotEqual(FriendPushCopy.ProfileViewed(me, day.AddDays(1)).Key, p.Key);
    }

    [Fact]
    public void Args_carry_ids_or_a_tab_only()
    {
        var p = FriendPushCopy.RequestReceived(Guid.NewGuid(), "Aman Rawat", Now);
        Assert.Equal("{\"tab\":\"received\"}", p.ArgsJson);
    }
}
