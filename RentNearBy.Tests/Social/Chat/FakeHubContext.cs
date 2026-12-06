using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Hubs;

namespace RentNearBy.Tests.Social.Chat;

// In-memory IHubContext<ChatHub>: a group registry (dm_{userId} -> subscriber) and a received-event list per subscriber. No network.
// A call either reaches every target or throws before delivering anything (like a failed SignalR send), so a retry never duplicates.
public sealed class FakeHubContext : IHubContext<ChatHub>
{
    // Tick = the hub tick taken when the call that delivered it was made (before any gate), so it orders against producer ticks.
    public sealed record Received(string Event, object? Arg, long Tick = 0);

    public sealed class Subscriber(string connectionId)
    {
        private readonly List<Received> _received = [];
        public string ConnectionId { get; } = connectionId;

        public void Receive(string ev, object? arg, long tick = 0)
        {
            lock (_received) _received.Add(new Received(ev, arg, tick));
        }

        public List<Received> Snapshot()
        {
            lock (_received) return [.. _received];
        }
    }

    private readonly ConcurrentDictionary<string, Subscriber> _byGroup = new();
    private readonly ConcurrentDictionary<string, Subscriber> _byConnection = new();
    private readonly object _gate = new();
    private TaskCompletionSource _open = Completed();
    private long _calls;
    private long _tick;

    // Runs before every delivery with the event name and the first argument; throw to fail the call, await to delay it.
    public Func<string, object?, CancellationToken, Task>? Intercept { get; set; }

    // Runs after Intercept with the targets of the call; return an exception to fail the whole call before anything is delivered.
    public Func<string, IReadOnlyCollection<Subscriber>, Exception?>? FailTargets { get; set; }

    // Runs when a call failed (Intercept or FailTargets threw) with the tick of the failure and the targets that did not get the event.
    public Action<string, object?, IReadOnlyCollection<Subscriber>, long>? Failed { get; set; }

    // One global monotonic clock shared by producers (enqueue) and hub calls (entry), for before/after checks.
    public long Tick() => Interlocked.Increment(ref _tick);

    public long Calls => Interlocked.Read(ref _calls);

    public IHubClients Clients { get; }

    public IGroupManager Groups { get; }

    public FakeHubContext()
    {
        Clients = new ClientsFake(this);
        Groups = new GroupsFake(this);
    }

    public IReadOnlyCollection<Subscriber> Subscribers => _byConnection.Values.ToList();

    public Subscriber Subscribe(string connectionId, params string[] groups)
    {
        var s = _byConnection.GetOrAdd(connectionId, id => new Subscriber(id));
        foreach (var g in groups) _byGroup[g] = s;
        return s;
    }

    // Every send waits at the gate until Resume(): a stuck hub, so the flush queue backs up.
    public void Pause()
    {
        lock (_gate)
            if (_open.Task.IsCompleted) _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume()
    {
        lock (_gate) _open.TrySetResult();
    }

    private static TaskCompletionSource Completed()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private async Task DeliverAsync(IEnumerable<Subscriber> targets, string method, object?[] args, CancellationToken ct)
    {
        var tick = Tick();
        Task gate;
        lock (_gate) gate = _open.Task;
        if (!gate.IsCompleted) await gate.WaitAsync(ct);
        Interlocked.Increment(ref _calls);
        var arg = args.Length > 0 ? args[0] : null;
        var list = targets as IReadOnlyCollection<Subscriber> ?? targets.ToList();
        try
        {
            if (Intercept is { } hook) await hook(method, arg, ct);
            if (FailTargets?.Invoke(method, list) is { } failure) throw failure;
        }
        catch
        {
            Failed?.Invoke(method, arg, list, Tick());
            throw;
        }

        foreach (var s in list) s.Receive(method, arg, tick);
    }

    private sealed class Proxy(FakeHubContext hub, Func<IEnumerable<Subscriber>> targets) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            => hub.DeliverAsync(targets().ToList(), method, args, cancellationToken);
    }

    private sealed class ClientsFake(FakeHubContext hub) : IHubClients
    {
        private IClientProxy Of(Func<IEnumerable<Subscriber>> targets) => new Proxy(hub, targets);

        private IEnumerable<Subscriber> ByGroups(IEnumerable<string> names)
            => names.Distinct().Select(n => hub._byGroup.GetValueOrDefault(n)).OfType<Subscriber>().Distinct();

        public IClientProxy All => Of(() => hub._byConnection.Values);
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Of(() => hub._byConnection.Values.Where(s => !excludedConnectionIds.Contains(s.ConnectionId)));
        public IClientProxy Client(string connectionId) => Of(() => ByConnections([connectionId]));
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Of(() => ByConnections(connectionIds));
        public IClientProxy Group(string groupName) => Of(() => ByGroups([groupName]));
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Of(() => ByGroups([groupName]).Where(s => !excludedConnectionIds.Contains(s.ConnectionId)));
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Of(() => ByGroups(groupNames));
        public IClientProxy User(string userId) => Of(() => []);
        public IClientProxy Users(IReadOnlyList<string> userIds) => Of(() => []);

        private IEnumerable<Subscriber> ByConnections(IEnumerable<string> ids)
            => ids.Select(i => hub._byConnection.GetValueOrDefault(i)).OfType<Subscriber>();
    }

    private sealed class GroupsFake(FakeHubContext hub) : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            if (hub._byConnection.TryGetValue(connectionId, out var s)) hub._byGroup[groupName] = s;
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            hub._byGroup.TryRemove(groupName, out _);
            return Task.CompletedTask;
        }
    }
}
