using System.Reflection;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Outings.Model;

// Who may start a direct chat: Everyone or Friends. The follow values are gone.
public class MessagePoliciesPinTests
{
    [Fact]
    public void MessagePolicies_HaveExactlyTwoValues()
    {
        Assert.Equal(new[] { "Everyone", "Friends" }, MessagePolicies.All.ToArray());
        Assert.Equal("'Everyone', 'Friends'", MessagePolicies.SqlList);
        var constants = typeof(MessagePolicies).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.Equal(2, constants.Count);
        Assert.DoesNotContain("Following", constants);
        Assert.DoesNotContain("Buddies", constants);
    }
}
