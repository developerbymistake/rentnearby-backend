using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Social;

public class PostNotifyReview2Tests
{
    // A Free member's send into a trip room keeps its 30 / min ChatSend permit: only a stale or scripted client sends there
    // (the app shows the Plus panel in place of the composer), and there is no global limiter behind it.
    [Fact]
    public void A_refused_group_chat_send_keeps_the_anti_flood_permit()
    {
        Assert.False(SocialRateLimits.ChatSendGivesBack(SocialErrorTypes.PlusRequired));
        Assert.Equal(403, SocialErrorTypes.StatusOf(SocialErrorTypes.PlusRequired));
    }
}
