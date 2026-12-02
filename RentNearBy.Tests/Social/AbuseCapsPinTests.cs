using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Buddy.Foundation;

namespace RentNearBy.Tests.Social;

// Abuse guards: a chat send that stored nothing gives its permit back only for the listed errors.
public class AbuseCapsPinTests
{
    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([BuddySources.Root(), .. parts]));

    [Theory]
    [InlineData(SocialErrorTypes.PlusRequired, false)]         // safety review 2: a scripted Free sender stays throttled at 30 / min
    [InlineData(SocialErrorTypes.GuidelinesNotAccepted, true)]
    [InlineData(SocialErrorTypes.AwaitingReply, true)]
    [InlineData(SocialErrorTypes.RoomNotFound, false)]          // probing unknown rooms keeps costing
    [InlineData(SocialErrorTypes.CannotMessage, false)]
    public void A_chat_send_that_stored_nothing_gives_its_permit_back(string type, bool givesBack)
        => Assert.Equal(givesBack, SocialRateLimits.ChatSendGivesBack(type));

    [Fact]
    public void Rest_and_hub_sends_share_the_permit_rule()
    {
        Assert.Contains("SocialRateLimits.ChatSendGivesBack(result.ErrorType!)", Src("RentNearBy.Api", "Handlers", "Social", "SocialChatHandlers.cs"));
        Assert.Contains("SocialRateLimits.ChatSendGivesBack(result.ErrorType!)", Src("RentNearBy.Api", "Hubs", "ChatHub.cs"));
    }
}
