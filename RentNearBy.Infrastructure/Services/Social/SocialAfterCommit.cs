using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// Scoped collector of what goes out after a social transaction commits: chat hub events, DmUnread counts, SocialChanged and
// PlanChanged hints and the outbox wake. Services add to it inside the transaction; whoever commits calls FlushAsync after the
// commit (Clear at the start of every attempt, so a retried or rolled-back unit sends nothing). Hub events are queued
// (ISocialRealtime), never awaited by the request.
public sealed class SocialAfterCommit(
    ApplicationDbContext db, ISocialRealtime realtime, IBuddyLiveHints hints, INoticeWriter notices,
    ISocialUnreadSource? unreadSource = null, ILogger<SocialAfterCommit>? logger = null, IChatPushMarkers? markers = null)
{
    private readonly ISocialUnreadSource _unreadSource = unreadSource ?? new DbSocialUnreadSource(db);
    private readonly IChatPushMarkers _markers = markers ?? new DbChatPushMarkers(db);
    private readonly List<(Guid RoomId, long Seq)> _pushSettled = [];
    private readonly List<(Guid RoomId, long LastSeq, Guid[] Users)> _roomUnread = [];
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

    // Group rooms: one DmUnread per user carrying the room's head, so the app stops guessing the badge.
    public void RoomUnreadFor(Guid roomId, long lastSeq, IEnumerable<Guid> users) => _roomUnread.Add((roomId, lastSeq, users.Distinct().ToArray()));

    public void Hint(string scope, params Guid[] users) => _hints.Add((scope, users));

    // PlanChanged {tripId, scope} to these users (tripId null = a user scope).
    public void Plan(Guid? tripId, string scope, params Guid[] users) => _plan.Add((tripId, scope, users));

    // PlanChanged {tripId, scope} to the outing_{tripId} watch group.
    public void Watchers(Guid tripId, string scope) => _watchers.Add((tripId, scope));

    public void Wake() => _wake = true;

    // The push step of this stored message finished without throwing (pushed, collapsed, or nothing to push): its pending marker goes
    // in the flush. A message whose push threw is not added: the marker stays for ChatPushSweepJob.
    public void PushSettled(Guid roomId, long seq) => _pushSettled.Add((roomId, seq));

    public void Clear()
    {
        _events.Clear();
        _hints.Clear();
        _plan.Clear();
        _watchers.Clear();
        _unread.Clear();
        _roomUnread.Clear();
        _pushSettled.Clear();
        _wake = false;
    }

    // After the commit the message is stored, so nothing here may undo or hide it: no caller token (a dropped socket must not stop
    // the fan-out), hub events first and DmUnread as a second flush, every stage logged and isolated. A stage drops what it
    // handled only after it succeeded; a failed stage keeps its items for a later flush of the same unit.
    public async Task FlushAsync(CancellationToken ct = default)
    {
        _ = ct;
        if (_wake)
        {
            _wake = false;
            notices.Wake();
        }
        if (_pushSettled.Count > 0)
        {
            var settled = _pushSettled.ToList();
            if (await Stage("pushmarker", () => _markers.ClearAsync(settled))) _pushSettled.RemoveAll(settled.Contains);
        }
        if (_events.Count > 0)
        {
            var events = _events.ToList();
            if (await Stage("events", () => realtime.SendAsync(events))) _events.RemoveAll(events.Contains);
        }
        if (_unread.Count > 0 || _roomUnread.Count > 0) await FlushUnreadAsync();
        foreach (var group in _hints.GroupBy(h => h.Scope).ToList()) // batch-loop: one hint call per scope
            if (await Stage("hints", () => hints.SocialChangedAsync(group.Key, group.SelectMany(h => h.Users).Distinct().ToList())))
                _hints.RemoveAll(h => h.Scope == group.Key);
        foreach (var group in _plan.GroupBy(h => (h.TripId, h.Scope)).ToList()) // batch-loop: one hint call per (trip, scope)
            if (await Stage("plan", () => hints.PlanChangedAsync(group.Key.TripId, group.Key.Scope, group.SelectMany(h => h.Users).Distinct().ToList())))
                _plan.RemoveAll(h => (h.TripId, h.Scope) == group.Key);
        foreach (var (tripId, scope) in _watchers.ToList()) // batch-loop: one group send per (trip, scope)
            if (await Stage("watchers", () => hints.PlanWatchersAsync(tripId, scope))) _watchers.Remove((tripId, scope));
    }

    private async Task FlushUnreadAsync()
    {
        var users = _unread.ToList();
        var rooms = _roomUnread.ToList();
        var all = users.Concat(rooms.SelectMany(r => r.Users)).Distinct().ToList();
        ChatUnreadCache.Invalidate(all);
        var done = await Stage("unread", async () =>
        {
            var counts = await _unreadSource.CountsAsync(all, CancellationToken.None);
            await realtime.SendAsync(UnreadEvents(all, rooms, counts));
        });
        if (!done) return;
        _unread.ExceptWith(users);
        _roomUnread.RemoveAll(rooms.Contains);
    }

    // A user of a group room gets the room's head with his totals; everyone else the plain totals (the wire shape of old).
    internal static List<SocialHubEvent> UnreadEvents(
        IEnumerable<Guid> users, IReadOnlyList<(Guid RoomId, long LastSeq, Guid[] Users)> rooms, IReadOnlyDictionary<Guid, ChatUnreadDto> counts)
        => users.Select(u =>
        {
            var c = counts.GetValueOrDefault(u) ?? new ChatUnreadDto();
            var room = rooms.LastOrDefault(r => r.Users.Contains(u));
            return new SocialHubEvent(u, SocialHubEventNames.DmUnread, room.Users is null
                ? c
                : new { people = c.People, trips = c.Trips, requests = c.Requests, official = c.Official, total = c.Total, roomId = room.RoomId, lastSeq = room.LastSeq });
        }).ToList();

    private async Task<bool> Stage(string name, Func<Task> work)
    {
        try
        {
            await work();
            return true;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Social after-commit stage {Stage} failed; the stored message is unaffected", name);
            ChatMetrics.Failed(name);
            return false;
        }
    }
}

// Drops the pending push markers of messages whose push step is done. One statement for the whole flush.
public interface IChatPushMarkers
{
    Task ClearAsync(IReadOnlyCollection<(Guid RoomId, long Seq)> messages);
}

internal sealed class DbChatPushMarkers(ApplicationDbContext db) : IChatPushMarkers
{
    internal const string ClearSql = """
        DELETE FROM "ChatPushPending" p USING unnest(@rooms, @seqs) AS d("RoomId", "Seq")
        WHERE p."RoomId" = d."RoomId" AND p."Seq" = d."Seq"
        """;

    public Task ClearAsync(IReadOnlyCollection<(Guid RoomId, long Seq)> messages)
        => db.Database.ExecuteSqlRawAsync(ClearSql,
        [
            Uuids("rooms", messages.Select(m => m.RoomId).ToArray()),
            new Npgsql.NpgsqlParameter("seqs", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint) { Value = messages.Select(m => m.Seq).ToArray() },
        ], CancellationToken.None);
}
