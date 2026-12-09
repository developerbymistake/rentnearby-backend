using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Social.OfficialChat;

public class OfficialChatNudgeTests
{
    [Fact]
    public async Task Nudge_is_one_group_send_with_the_seq()
    {
        var hub = new FakeHub();
        await OfficialChatAdminHandlers.NudgeAsync(hub, NullLoggerFactory.Instance, 7);

        var sent = Assert.Single(hub.Sent);
        Assert.Equal(OfficialChatRules.HubGroup, sent.Group);
        Assert.Equal(OfficialChatRules.HubEvent, sent.Method);
        Assert.Equal(7L, sent.Args[0]!.GetType().GetProperty("seq")!.GetValue(sent.Args[0]));
    }

    [Fact]
    public async Task Failed_nudge_never_throws()
    {
        var hub = new FakeHub { Fail = true };
        await OfficialChatAdminHandlers.NudgeAsync(hub, NullLoggerFactory.Instance, 7);
        Assert.Empty(hub.Sent);
    }

    private sealed class FakeHub : IHubContext<ChatHub>
    {
        public List<(string Group, string Method, object?[] Args)> Sent { get; } = [];
        public bool Fail { get; init; }
        public IHubClients Clients => new FakeClients(this);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class FakeClients(FakeHub owner) : IHubClients
    {
        public IClientProxy Group(string groupName) => new Proxy(owner, groupName);
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class Proxy(FakeHub owner, string group) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (owner.Fail) throw new InvalidOperationException("down");
            owner.Sent.Add((group, method, args));
            return Task.CompletedTask;
        }
    }
}
