using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Outings.Security;
using static RentNearBy.Infrastructure.Services.Social.SocialChatSync;

namespace RentNearBy.Tests.Social.Chat;

// Chat gap fixes (sync change time, left member, push copy, fan-out join predicate, hub resync spread and activity touch).
public class ChatGapFixTests
{
    private static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    [Fact]
    public void The_change_time_includes_the_trip_row_that_send_mode_and_plan_lock_move()
    {
        Assert.Contains("t.\"UpdatedAt\"", ChangedAt);
        Assert.Contains("\"UpdatedAt\" = now()", SocialChatService.TouchTripSql);
        Assert.Contains("\"UpdatedAt\" = now()", OutingLockReconcile.ApplySql);
    }

    [Fact]
    public void Send_mode_touches_the_trip_before_it_writes_the_room_so_the_lock_order_is_trip_then_room()
    {
        var src = File.ReadAllText(Path.Combine(Src("RentNearBy.Infrastructure"), "Services", "Social", "SocialChatService.cs"));
        var run = src[src.IndexOf("SetSendModeAsync", StringComparison.Ordinal)..];
        Assert.True(run.IndexOf("TouchTripSql", StringComparison.Ordinal) < run.IndexOf("SqlQueryRaw<Guid>(SetSql", StringComparison.Ordinal));
    }

    [Fact]
    public void A_left_member_is_moved_only_by_his_own_leave_not_by_room_messages()
    {
        var sql = Norm(ChangedAt);
        Assert.Contains("CASE WHEN mm.\"LeftAt\" IS NULL THEN GREATEST(COALESCE(r.\"LastMessageAt\", r.\"CreatedAt\"), mm.\"SortAt\") ELSE mm.\"LeftAt\" END", sql);
        Assert.DoesNotContain("GREATEST(COALESCE(r.\"LastMessageAt\", r.\"CreatedAt\"), mm.\"SortAt\", mm.\"LeftAt\"", sql);
    }

    [Fact]
    public void A_decline_moves_only_the_declining_side()
        => Assert.Contains("CASE WHEN r.\"RequestedByUserId\" IS DISTINCT FROM mm.\"UserId\" THEN r.\"DeclinedAt\" END", Norm(ChangedAt));

    [Fact]
    public void A_left_head_shows_no_activity_after_the_leave()
    {
        var left = new DateTime(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);
        var row = new SyncRow
        {
            RoomId = Guid.NewGuid(), Kind = ChatKinds.Trip, LastSeq = 40, UnreadCount = 7, LeftAt = left,
            LastMessageAt = DateTime.SpecifyKind(left.AddHours(3), DateTimeKind.Unspecified), GoneReason = ChatLockReasons.Removed,
        };
        var head = ToHead(row, Guid.NewGuid(), true, true, true, false);
        Assert.Equal(0, head.LastSeq);
        Assert.Equal(left, head.LastMessageAt);
        Assert.Equal(0, head.Unread);
        Assert.Equal(ChatLocks.Left, head.Lock);
        Assert.Equal(ChatLockReasons.Removed, head.LockReason);
    }

    [Fact]
    public void A_live_head_keeps_its_seq_and_message_time()
    {
        var at = new DateTime(2026, 12, 6, 9, 0, 0, DateTimeKind.Unspecified);
        var head = ToHead(new SyncRow { RoomId = Guid.NewGuid(), LastSeq = 12, LastMessageAt = at }, Guid.NewGuid(), true, true, true, false);
        Assert.Equal(12, head.LastSeq);
        Assert.Equal(DateTime.SpecifyKind(at, DateTimeKind.Utc), head.LastMessageAt);
    }

    [Fact]
    public void Group_push_names_the_plan_and_the_sender_never_the_text()
    {
        var spec = OutingPushCopy.ChatMessage(Guid.NewGuid(), Guid.NewGuid(), "Neha Bisht", "Kasol weekend", 4, DateTime.UtcNow);
        Assert.Equal("Kasol weekend", spec.Title);
        Assert.Equal("Neha sent a message", spec.Body);
        Assert.StartsWith("dm:", spec.Tag);
    }

    [Fact]
    public void Group_push_without_a_title_or_name_falls_back()
    {
        var spec = OutingPushCopy.ChatMessage(Guid.NewGuid(), Guid.NewGuid(), null, " ", 0, DateTime.UtcNow);
        Assert.Equal("New message", spec.Title);
        Assert.Equal("Someone sent a message", spec.Body);
    }

    [Fact]
    public void Group_push_key_follows_the_read_floor_not_the_clock()
    {
        var room = Guid.NewGuid();
        var user = Guid.NewGuid();
        var at = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(OutingPushKeys.ChatByRead(room, user, 5, at), OutingPushKeys.ChatByRead(room, user, 5, at.AddMinutes(1)));
        Assert.NotEqual(OutingPushKeys.ChatByRead(room, user, 5, at), OutingPushKeys.ChatByRead(room, user, 8, at));
        Assert.NotEqual(OutingPushKeys.ChatByRead(room, user, 5, at), OutingPushKeys.ChatByRead(Guid.NewGuid(), user, 5, at));
        Assert.True(OutingPushKeys.ChatByRead(room, user, long.MaxValue, DateTime.MaxValue).Length <= 120);
    }

    [Fact]
    public void Group_push_key_turns_every_ten_minutes_so_a_lost_push_is_bounded()
    {
        var room = Guid.NewGuid();
        var user = Guid.NewGuid();
        var start = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(600, OutingPushKeys.ChatGroupBucketSeconds);
        Assert.Equal(OutingPushKeys.ChatByRead(room, user, 5, start), OutingPushKeys.ChatByRead(room, user, 5, start.AddMinutes(9).AddSeconds(59)));
        Assert.NotEqual(OutingPushKeys.ChatByRead(room, user, 5, start), OutingPushKeys.ChatByRead(room, user, 5, start.AddMinutes(10)));
    }

    [Fact]
    public void A_stored_message_never_answers_too_many_requests_when_only_the_fan_out_failed()
    {
        var src = File.ReadAllText(Path.Combine(Src("RentNearBy.Infrastructure"), "Services", "Social", "SocialChatService.cs"));
        var send = src[src.IndexOf("await RestoreDirectAsync(me, slot, result, ct);", StringComparison.Ordinal)..];
        send = send[..send.IndexOf("ReplayMarker)", StringComparison.Ordinal)];
        Assert.DoesNotContain("TooManyRequests", send);
        Assert.Contains("return result;", send);
    }

    [Fact]
    public void A_places_edit_does_not_move_every_members_sync_head()
    {
        var src = File.ReadAllText(Path.Combine(Src("RentNearBy.Infrastructure"), "Services", "Outings", "OutingPlacesService.cs"));
        var bump = src[src.IndexOf("private const string BumpSql", StringComparison.Ordinal)..];
        bump = bump[..bump.IndexOf("\"\"\";", 40, StringComparison.Ordinal)];
        Assert.Contains("PlacesVersion", bump);
        Assert.DoesNotContain("UpdatedAt", bump);
    }

    [Fact]
    public void A_repeat_read_resends_the_trip_ticks_from_one_below_the_stored_mark()
    {
        Assert.Equal(7, SocialChatService.RepeatReadBefore(8, 8));
        Assert.Equal(7, SocialChatService.RepeatReadBefore(8, 12));
        Assert.Equal(0, SocialChatService.RepeatReadBefore(0, 0));
        Assert.Equal(3, SocialChatService.RepeatReadBefore(9, 3));
        var room = Guid.NewGuid();
        var reader = Guid.NewGuid();
        var peer = Guid.NewGuid();
        var events = SocialChatService.TripReadEvents(reader, room, SocialChatService.RepeatReadBefore(8, 8), [(peer, 8L), (Guid.NewGuid(), 5L)]);
        Assert.Equal([peer], events.Select(e => e.UserId));
        Assert.Equal(4, SocialChatService.ReadRepeatMax);
    }

    [Fact]
    public void A_read_that_did_not_move_is_repaired_through_a_rate_limited_gate_not_dropped()
    {
        var src = File.ReadAllText(Path.Combine(Src("RentNearBy.Infrastructure"), "Services", "Social", "SocialChatService.Read.cs"));
        Assert.Contains("ReadRepeatAllowedAsync(me, roomId)", src);
        Assert.DoesNotContain("if (r.Seq <= r.ReadBefore) return", src);
    }

    [Fact]
    public void The_fan_out_leaves_out_a_member_who_joined_after_the_message()
    {
        Assert.Contains("m.\"JoinedSeq\" < @seq", SocialChatService.RoomFanSql);
        Assert.Contains("FOR UPDATE", TripGroupChat.RoomLockSql);
    }

    [Fact]
    public async Task A_resync_to_everyone_is_spread_over_chunks_with_their_own_delay()
    {
        var hub = new FakeHubContext();
        var registry = new HubConnectionRegistry();
        for (var i = 0; i < 2500; i++)
        {
            var id = "c" + i;
            hub.Subscribe(id);
            registry.Add(Guid.NewGuid(), new HubCaller(id, HubKit.Seeker(Guid.NewGuid())));
        }
        var sender = new SocialHubEvents(hub, NullLogger<SocialHubEvents>.Instance, registry: registry);
        Assert.True(await sender.SendResyncAsync(null, DmResyncReasons.Overflow, 1_000_000));
        Assert.Equal(3, hub.Calls);
        var delays = hub.Subscribers.Select(s => System.Text.Json.JsonSerializer.Serialize(s.Snapshot().Single().Arg)).Distinct().ToList();
        Assert.True(delays.Count >= 2);
    }

    [Fact]
    public async Task A_send_or_read_marks_the_connection_most_recently_active()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var callers = Enumerable.Range(1, 6).Select(i => new HubCaller("c" + i, HubKit.Seeker(user))).ToList();
        for (var i = 0; i < 5; i++) registry.Add(user, callers[i]);
        var hub = HubKit.Hub(callers[0], new HubGroupLog());
        var services = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();
        var ctx = new HubInvocationContext(callers[0], services, hub, typeof(ChatHub).GetMethod(nameof(ChatHub.DmRead))!, []);
        await new SocialHubFilter().InvokeMethodAsync(ctx, _ => ValueTask.FromResult<object?>(null));
        Assert.Equal(["c2"], registry.AddOrEvict(user, callers[5]).Select(c => c.ConnectionId));
    }

    private static string Src(string project)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, project))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, project);
    }
}
