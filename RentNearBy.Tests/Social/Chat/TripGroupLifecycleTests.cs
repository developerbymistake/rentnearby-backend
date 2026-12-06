using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Chat;

// G5, G9, G12, G14: the lifecycle of a plan room. No database in the Fact tests: SQL text, pure payload builders, a fake hub.
public class TripGroupLifecycleTests
{
    private static readonly Guid Room = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Trip = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");
    private static readonly Guid Other = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000003");
    private static readonly Guid A = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private static Dictionary<string, JsonElement> Props(object payload)
        => JsonSerializer.SerializeToElement(payload).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    private static string Src(params string[] path) => File.ReadAllText(Path.Combine([OutingModel.Root, .. path]));

    [Theory]
    [InlineData(ChatLockReasons.Left)]
    [InlineData(ChatLockReasons.Removed)]
    [InlineData(ChatLockReasons.Closed)]
    public void The_leavers_room_event_carries_the_reason_and_stays_lock_left(string reason)
    {
        var p = Props(TripGroupChat.GonePayload(Room, Trip, reason));
        Assert.Equal(reason, p["lockReason"].GetString());
        Assert.Equal(ChatLocks.Left, p["lock"].GetString());
        Assert.Equal(Trip, p["tripId"].GetGuid());
    }

    [Fact]
    public void Removal_and_owner_deletion_write_their_reason_and_a_plain_leave_stays_left()
    {
        Assert.Contains("OnMemberGoneAsync(tripId, userId, ChatLockReasons.Removed, c)", Src("RentNearBy.Infrastructure", "Services", "Buddy", "Be2", "TripMemberService.cs"));
        Assert.Contains("OnMemberGoneAsync(tripId, me, c)", Src("RentNearBy.Infrastructure", "Services", "Buddy", "Be2", "TripMemberService.cs"));
        var chat = Src("RentNearBy.Infrastructure", "Services", "Social", "TripGroupChat.cs");
        Assert.Contains("GonePayload(room.Key.RoomId, room.Key.TripId, ChatLockReasons.Closed)", chat);
        Assert.Contains("OnMemberGoneFromAsync(userId, [tripId], ChatLockReasons.Left, ct)", chat);
        Assert.Contains("OnOutingsDeletedAsync(owned", Src("RentNearBy.Infrastructure", "Services", "Outings", "OutingDeletionParticipant.cs"));
    }

    private sealed class OldFake : ITripGroupChat
    {
        public string? Called;
        public Task<Guid> OnOutingCreatedAsync(Guid tripId, Guid ownerId, CancellationToken ct = default) => Task.FromResult(Guid.Empty);
        public Task<Guid> OnMemberJoinedAsync(Guid tripId, Guid userId, CancellationToken ct = default) => Task.FromResult(Guid.Empty);
        public Task OnMemberGoneAsync(Guid tripId, Guid userId, CancellationToken ct = default) { Called = "one"; return Task.CompletedTask; }
        public Task OnMemberGoneFromAsync(Guid userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default) { Called = "many"; return Task.CompletedTask; }
        public Task OnOutingChangedAsync(Guid tripId, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnOutingDeletedAsync(Guid tripId, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnOutingsDeletedAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnOutingHiddenAsync(Guid tripId, bool hidden, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendModeChangedAsync(Guid roomId, Guid ownerId, bool onlyOwner, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task An_implementer_without_the_reason_overloads_still_gets_the_plain_calls()
    {
        var fake = new OldFake();
        ITripGroupChat chat = fake;
        await chat.OnMemberGoneAsync(Trip, A, ChatLockReasons.Removed);
        Assert.Equal("one", fake.Called);
        await chat.OnMemberGoneFromAsync(A, [Trip], ChatLockReasons.Closed);
        Assert.Equal("many", fake.Called);
    }

    [Fact]
    public void System_lines_leave_the_preview_and_the_list_order_alone()
    {
        Assert.DoesNotContain("LastPreview", TripGroupChat.SystemLineSql);
        Assert.DoesNotContain("LastMessageAt", TripGroupChat.SystemLineSql);
        Assert.Contains("\"LastSeq\" = \"LastSeq\" + 1", TripGroupChat.SystemLineSql);
        Assert.Contains("INSERT INTO \"ChatMessages\"", TripGroupChat.SystemLineSql);
    }

    [Fact]
    public void A_rejoin_keeps_the_sent_count()
    {
        Assert.DoesNotContain("SentCount", TripGroupChat.MemberSql);
        Assert.Contains("\"LeftAt\" = NULL", TripGroupChat.MemberSql);
        Assert.Contains("WHERE cm.\"LeftAt\" IS NOT NULL", TripGroupChat.MemberSql);
    }

    [Fact]
    public void Edit_and_unhide_send_a_refresh_and_never_a_room_change_without_a_lock()
    {
        var src = Src("RentNearBy.Infrastructure", "Services", "Social", "TripGroupChat.cs");
        Assert.Contains("RefreshPayload(room.RoomId, tripId)", src);
        Assert.Contains("SocialHubEventNames.DmRoomRefresh, payload", src);
        Assert.Contains("(SocialHubEventNames.DmRoomRefresh, RefreshPayload(room.RoomId, tripId))", src);
        Assert.DoesNotContain("status = ChatRoomStatuses.Active, tripId }", src);
        Assert.Equal(["roomId", "tripId"], Props(TripGroupChat.RefreshPayload(Room, Trip)).Keys.OrderBy(k => k).ToArray());
        Assert.Equal(OutingChatLocks.ReadOnly, Props(TripGroupChat.LockPayload(Room, Trip, OutingChatLocks.ReadOnly))["lock"].GetString());
    }

    [Fact]
    public void The_lock_reconcile_hints_every_live_member_readonly_on_lock_and_refresh_on_unlock()
    {
        TripGroupChat.TripRoomMember M(Guid user, Guid room, Guid trip) => new() { RoomId = room, UserId = user, TripId = trip };
        var otherRoom = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000009");
        var events = TripGroupChat.LockHintEvents(
            [M(A, Room, Trip), M(B, Room, Trip), M(A, otherRoom, Other)], new HashSet<Guid> { Trip }, new HashSet<Guid> { Other });

        var locked = events.Where(e => e.Event == SocialHubEventNames.DmRoomChanged).ToList();
        Assert.Equal(new[] { A, B }.OrderBy(x => x), locked.Select(e => e.UserId).OrderBy(x => x));
        Assert.All(locked, e => Assert.Equal(OutingChatLocks.ReadOnly, Props(e.Payload)["lock"].GetString()));
        var refresh = Assert.Single(events, e => e.Event == SocialHubEventNames.DmRoomRefresh);
        Assert.Equal(A, refresh.UserId);
        Assert.False(Props(refresh.Payload).ContainsKey("lock"));
    }

    [Fact]
    public void A_trip_that_did_not_change_sends_nothing()
        => Assert.Empty(TripGroupChat.LockHintEvents([new() { RoomId = Room, UserId = A, TripId = Trip }], new HashSet<Guid>(), new HashSet<Guid>()));

    [Fact]
    public void The_reconcile_sends_the_hints_after_its_commit_only()
    {
        var src = Src("RentNearBy.Infrastructure", "Services", "Outings", "OutingLockReconcile.cs");
        var apply = src[src.IndexOf("public async Task<OutingLockResult> ApplyAsync", StringComparison.Ordinal)..src.IndexOf("internal static string? LockSkipState", StringComparison.Ordinal)];
        Assert.DoesNotContain("SendLockHintsAsync", apply);
        Assert.Contains("TripGroupChat.SendLockHintsAsync(db, realtime", src);
    }

    [Fact]
    public async Task The_hint_send_with_no_trip_touches_no_database()
    {
        var hub = new RecordingSocialRealtime();
        await TripGroupChat.SendLockHintsAsync(null!, hub, [], []);
        Assert.Empty(hub.Sent);
    }
}

// Needs RENTNEARBY_TEST_DB; not run on a local machine.
public class TripGroupLifecycleIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Join_and_leave_lines_keep_the_preview_and_a_rejoin_keeps_the_sent_count()
    {
        await using var ctx = CreateContext();
        var p = await BuddySeed.UsersAsync(ctx, 2);
        var trip = await BuddySeed.TripAsync(ctx, p[0]);
        var realtime = new RecordingSocialRealtime();
        var chat = SocialTestSeams.GroupChat(ctx, SocialTestSeams.AfterCommit(ctx, realtime));
        var room = await chat.OnOutingCreatedAsync(trip, p[0]);
        await ctx.Database.ExecuteSqlRawAsync("UPDATE \"ChatRooms\" SET \"LastPreview\" = 'real', \"LastMessageAt\" = now() - interval '1 hour' WHERE \"Id\" = {0}", room);

        await chat.OnMemberJoinedAsync(trip, p[1]);
        await ctx.Database.ExecuteSqlRawAsync("UPDATE \"ChatRoomMembers\" SET \"SentCount\" = 1 WHERE \"RoomId\" = {0} AND \"UserId\" = {1}", room, p[1]);
        await chat.OnMemberGoneAsync(trip, p[1], ChatLockReasons.Removed);
        await chat.OnMemberJoinedAsync(trip, p[1]);

        await using var check = CreateContext();
        var row = await check.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.Id == room);
        Assert.Equal("real", row.LastPreview);
        Assert.True(row.LastMessageAt is { } at && at < DateTime.UtcNow.AddMinutes(-30));
        Assert.Equal(1, (await check.Set<ChatRoomMember>().AsNoTracking().SingleAsync(m => m.RoomId == room && m.UserId == p[1])).SentCount);
    }
}
