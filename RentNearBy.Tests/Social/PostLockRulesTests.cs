using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Social;

// The owner delete rule: other joined travellers must be removed or have left first (count from Trips.MemberCount).
public class PostLockRulesTests
{
    [Fact]
    public void RemoveMembersFirst_is_a_409_and_not_a_plan_cap()
    {
        Assert.Equal(409, SocialErrorTypes.StatusOf(SocialErrorTypes.RemoveMembersFirst));
        Assert.Contains(SocialErrorTypes.RemoveMembersFirst, SocialErrorTypes.All);
        Assert.False(SocialErrorTypes.IsCap(SocialErrorTypes.RemoveMembersFirst));
    }

    [Fact]
    public void A_host_alone_may_delete()
        => Assert.Null(PostLockRules.DeleteRefusal(0));

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Other_joined_travellers_must_be_removed_first(int others)
    {
        var refusal = PostLockRules.DeleteRefusal(others)!;
        Assert.Equal(SocialErrorTypes.RemoveMembersFirst, refusal.ErrorType);
        Assert.Equal(others, (int)refusal.Data.GetType().GetProperty("count")!.GetValue(refusal.Data)!);
    }
}
