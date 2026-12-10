using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Trips;

public sealed class NextUpFacesTests
{
    private static TripTraveller Person(string name, bool owner = false, string status = TripMemberStatuses.Joined)
        => new(Guid.NewGuid(), name, null, owner, status, null);

    [Fact]
    public void Faces_keep_the_order_skip_former_and_blocked_and_stop_at_three()
    {
        var owner = Person("Aman", owner: true, status: "Owner");
        var blocked = Person("Bina");
        var left = Person("Chetan", status: TripMemberStatuses.Left);
        var third = Person("deepa");
        var fourth = Person("Esha");
        var fifth = Person("Farid");

        var faces = NextUpRules.Faces([owner, blocked, left, third, fourth, fifth], new HashSet<Guid> { blocked.UserId });

        Assert.Equal([owner.UserId, third.UserId, fourth.UserId], faces.Select(f => f.UserId));
        Assert.Equal(["A", "D", "E"], faces.Select(f => f.Initial));
    }
}
