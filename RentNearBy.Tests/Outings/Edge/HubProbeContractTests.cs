using System.Reflection;
using RentNearBy.Api.Hubs;

namespace RentNearBy.Tests.Outings.Edge;

// The app's HubLink.probeMethod ('UnwatchOuting', argument 'probe') is a cheap liveness call: a missing hub method makes every
// probe fail and the app tears down healthy sockets on each resume. Keep this method, with a string parameter, a no-op for a non-Guid id.
public class HubProbeContractTests
{
    [Fact]
    public void The_app_liveness_probe_method_exists_on_the_hub()
    {
        var m = typeof(ChatHub).GetMethod("UnwatchOuting", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(m);
        Assert.Single(m!.GetParameters());
        Assert.Equal(typeof(string), m.GetParameters()[0].ParameterType);
    }

    [Fact]
    public void The_removed_conversation_methods_are_gone()
    {
        Assert.Null(typeof(ChatHub).GetMethod("JoinConversation"));
        Assert.Null(typeof(ChatHub).GetMethod("LeaveConversation"));
    }
}
