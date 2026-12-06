using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Outings.Security;

internal sealed class HubCaller(string connectionId, ClaimsPrincipal user) : HubCallerContext
{
    public bool Aborted { get; private set; }
    public override string ConnectionId { get; } = connectionId;
    public override string? UserIdentifier => null;
    public override ClaimsPrincipal? User { get; } = user;
    public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
    public override IFeatureCollection Features { get; } = new FeatureCollection();
    public override CancellationToken ConnectionAborted => CancellationToken.None;
    public override void Abort() => Aborted = true;
}

internal sealed class HubGroupLog : IGroupManager
{
    private readonly List<(string Conn, string Group, bool Add)> _ops = [];

    public List<(string Conn, string Group)> Added => _ops.Where(o => o.Add).Select(o => (o.Conn, o.Group)).ToList();
    public List<(string Conn, string Group)> Removed => _ops.Where(o => !o.Add).Select(o => (o.Conn, o.Group)).ToList();

    public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken ct = default)
    {
        _ops.Add((connectionId, groupName, true));
        return Task.CompletedTask;
    }

    public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken ct = default)
    {
        _ops.Add((connectionId, groupName, false));
        return Task.CompletedTask;
    }

    // The groups a connection is in after every call so far.
    public IReadOnlyList<string> Of(string connectionId)
    {
        var set = new List<string>();
        foreach (var (conn, group, add) in _ops)
        {
            if (conn != connectionId) continue;
            set.Remove(group);
            if (add) set.Add(group);
        }
        return set;
    }
}

// Records what was sent to which target (group, groups, client) on the ONE socket.
internal sealed class HubClientsLog : IHubClients
{
    public List<(string Target, string Event, object?[] Args)> Sent { get; } = [];
    private int _count;

    // Safe to read while another thread sends (the flush queue drain).
    public int Count => Volatile.Read(ref _count);

    private sealed class Proxy(HubClientsLog log, string target) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            log.Sent.Add((target, method, args));
            Interlocked.Increment(ref log._count);
            return Task.CompletedTask;
        }
    }

    public IClientProxy All => new Proxy(this, "all");
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new Proxy(this, "allExcept");
    public IClientProxy Client(string connectionId) => new Proxy(this, "client:" + connectionId);
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new Proxy(this, "clients:" + string.Join(",", connectionIds));
    public IClientProxy Group(string groupName) => new Proxy(this, groupName);
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new Proxy(this, groupName);
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => new Proxy(this, string.Join(",", groupNames));
    public IClientProxy User(string userId) => new Proxy(this, "user:" + userId);
    public IClientProxy Users(IReadOnlyList<string> userIds) => new Proxy(this, "users");
}

internal sealed class HubSendLog : IHubContext<ChatHub>
{
    public HubClientsLog Log { get; } = new();
    public HubGroupLog GroupLog { get; } = new();

    public IHubClients Clients => Log;
    public IGroupManager Groups => GroupLog;
}

internal sealed class FakeAccess(Func<Guid, Guid, OutingRole> role) : IOutingAccess
{
    public int Calls { get; private set; }

    public Task<OutingRole> RoleAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        Calls++;
        return Task.FromResult(role(me, tripId));
    }

    public Task<OutingAccess> ReadAsync(Guid me, Guid tripId, CancellationToken ct = default) => Task.FromResult(OutingAccess.NotVisible);

    public Task<bool> CanSeeAsync(Guid me, Guid tripId, CancellationToken ct = default) => Task.FromResult(role(me, tripId) != OutingRole.None);
}

internal sealed class FakeChat(Func<BuddyResult<ChatMessageDto>> send) : ISocialChatService
{
    public int Sends { get; private set; }
    public int Reads { get; private set; }

    public Task<BuddyResult<ChatMessageDto>> SendAsync(Guid me, Guid roomId, Guid clientMessageId, string text, CancellationToken ct = default)
    {
        Sends++;
        return Task.FromResult(send());
    }

    public Task<BuddyResult<ChatUnreadDto>> ReadAsync(Guid me, Guid roomId, long seq, CancellationToken ct = default)
    {
        Reads++;
        return Task.FromResult(BuddyResult<ChatUnreadDto>.Success(new ChatUnreadDto()));
    }
}

internal sealed class RecordingCallerClients : IHubCallerClients
{
    public List<(string Conn, string Method)> Sent { get; } = [];
    public IClientProxy Client(string connectionId) => new Proxy(this, connectionId);
    public IClientProxy Caller => throw new NotSupportedException();
    public IClientProxy Others => throw new NotSupportedException();
    public IClientProxy All => throw new NotSupportedException();
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
    public IClientProxy Group(string groupName) => throw new NotSupportedException();
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
    public IClientProxy OthersInGroup(string groupName) => throw new NotSupportedException();
    public IClientProxy User(string userId) => throw new NotSupportedException();
    public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

    private sealed class Proxy(RecordingCallerClients owner, string conn) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            owner.Sent.Add((conn, method));
            return Task.CompletedTask;
        }
    }
}

internal static class HubKit
{
    public static ClaimsPrincipal Seeker(Guid id) => Caller(id, UserRoles.Seeker);

    public static ClaimsPrincipal Caller(Guid id, string? role)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()) };
        if (role != null) claims.Add(new Claim(ClaimTypes.Role, role));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    public static ChatHub Hub(HubCaller caller, IGroupManager groups, HubConnectionRegistry? registry = null, IHubCallerClients? clients = null)
        => new(registry ?? new HubConnectionRegistry()) { Context = caller, Groups = groups, Clients = clients! };
}
