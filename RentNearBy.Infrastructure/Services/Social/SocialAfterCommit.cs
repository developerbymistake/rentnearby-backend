using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Social;

// Scoped collector of what goes out after a social transaction commits: chat hub events, DmUnread counts, SocialChanged and
// PlanChanged hints and the outbox wake. Services add to it inside the transaction; whoever commits calls FlushAsync after the
// commit (Clear at the start of every attempt, so a retried or rolled-back unit sends nothing). Hub events are queued
// (ISocialRealtime), never awaited by the request.
public sealed class SocialAfterCommit(ApplicationDbContext db, ISocialRealtime realtime, IBuddyLiveHints hints, INoticeWriter notices)
{
    private readonly List<SocialHubEvent> _events = [];
    private readonly List<(string Scope, Guid[] Users)> _hints = [];
    private readonly List<(Guid? TripId, string Scope, Guid[] Users)> _plan = [];
    private readonly HashSet<(Guid TripId, string Scope)> _watchers = [];
    private readonly HashSet<Guid> _unread = [];
    private bool _wake;

    public void Add(SocialHubEvent e) => _events.Add(e);

    public void AddRange(IEnumerable<SocialHubEvent> events) => _events.AddRange(events);

    // Users whose chat unread counts changed: one DmUnread each after commit.
    public void UnreadFor(IEnumerable<Guid> users)
    {
        foreach (var u in users) _unread.Add(u);
    }

    public void Hint(string scope, params Guid[] users) => _hints.Add((scope, users));

    // PlanChanged {tripId, scope} to these users (tripId null = a user scope).
    public void Plan(Guid? tripId, string scope, params Guid[] users) => _plan.Add((tripId, scope, users));

    // PlanChanged {tripId, scope} to the outing_{tripId} watch group.
    public void Watchers(Guid tripId, string scope) => _watchers.Add((tripId, scope));

    public void Wake() => _wake = true;

    public void Clear()
    {
        _events.Clear();
        _hints.Clear();
        _plan.Clear();
        _watchers.Clear();
        _unread.Clear();
        _wake = false;
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        var events = _events.ToList();
        var pending = _hints.ToList();
        var plan = _plan.ToList();
        var watchers = _watchers.ToList();
        var unreadUsers = _unread.ToList();
        var wake = _wake;
        Clear();
        if (wake) notices.Wake();
        if (unreadUsers.Count > 0)
        {
            var counts = await SocialChatService.UnreadManyAsync(db, unreadUsers, ct);
            events.AddRange(unreadUsers.Select(u => new SocialHubEvent(u, SocialHubEventNames.DmUnread, counts.GetValueOrDefault(u) ?? new())));
        }
        if (events.Count > 0) await realtime.SendAsync(events);
        foreach (var group in pending.GroupBy(h => h.Scope)) // batch-loop: one hint call per scope
            await hints.SocialChangedAsync(group.Key, group.SelectMany(h => h.Users).Distinct().ToList());
        foreach (var group in plan.GroupBy(h => (h.TripId, h.Scope))) // batch-loop: one hint call per (trip, scope)
            await hints.PlanChangedAsync(group.Key.TripId, group.Key.Scope, group.SelectMany(h => h.Users).Distinct().ToList());
        foreach (var (tripId, scope) in watchers) // batch-loop: one group send per (trip, scope)
            await hints.PlanWatchersAsync(tripId, scope);
    }
}
