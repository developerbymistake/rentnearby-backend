using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Friends;

namespace RentNearBy.Tests.Social.Chat;

// SEC-2 (peer username only between friends), SEC-5 (a blocked sender's line is neither a preview nor unread) and VR1-06 (the
// chat start and the send-mode change wait at most 1 s for a lock and answer 429). Needs RENTNEARBY_TEST_DB; skipped without it.
public class ChatPrivacyIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Peer_username_is_sent_only_between_friends_on_preflight_and_room_rows()
    {
        await using var ctx = CreateContext();
        var target = await OutingJoinKit.SeekerAsync(ctx);
        var stranger = await OutingJoinKit.SeekerAsync(ctx);
        var friend = await OutingJoinKit.SeekerAsync(ctx);
        await FriendSeed.FriendsAsync(ctx, target, [friend]);
        var username = await ctx.Users.Where(u => u.Id == target).Select(u => u.Username).SingleAsync();
        Assert.False(string.IsNullOrEmpty(username));
        var kit = new OutingJoinKit(ctx);

        var strangerView = await kit.ChatService.WithUserAsync(stranger, target);
        Assert.True(strangerView.Ok, strangerView.ErrorType);
        Assert.Null(strangerView.Value!.Peer.Username);
        Assert.Equal(username, (await kit.ChatService.WithUserAsync(friend, target)).Value!.Peer.Username);

        var started = await kit.ChatService.StartAsync(stranger, target, Guid.NewGuid(), "Hello, are you going to Nainital?");
        Assert.True(started.Ok, started.ErrorType);
        Assert.Null(started.Value!.Room.Peer!.Username);
        var strangerRooms = await kit.ChatService.RoomsAsync(stranger, ChatBuckets.People, null, 30);
        Assert.All(strangerRooms.Items.Where(r => r.Peer?.UserId == target), r => Assert.Null(r.Peer!.Username));

        Assert.True((await kit.ChatService.StartAsync(friend, target, Guid.NewGuid(), "Hi again")).Ok);
        var friendRooms = await kit.ChatService.RoomsAsync(friend, ChatBuckets.People, null, 30);
        Assert.Equal(username, friendRooms.Items.Single(r => r.Peer?.UserId == target).Peer!.Username);
    }

    [IntegrationFact]
    public async Task A_blocked_senders_line_is_not_the_preview_nor_unread_on_rooms_and_trip_room()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx);
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var code = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
        var a = await OutingJoinKit.SeekerAsync(ctx);
        var b = await OutingJoinKit.SeekerAsync(ctx);
        var c = await OutingJoinKit.SeekerAsync(ctx);
        foreach (var m in new[] { a, b, c }) // batch-loop: three members
            Assert.True((await kit.Links.RedeemAsync(m, new RedeemInviteRequest { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() })).Ok);
        var room = await ctx.Set<ChatRoom>().Where(r => r.TripId == trip).Select(r => r.Id).SingleAsync();
        ctx.Set<UserBlock>().Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = a, BlockedId = b, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();

        var sent = await kit.ChatService.SendAsync(b, room, Guid.NewGuid(), "call me tonight");
        Assert.True(sent.Ok, sent.ErrorType);

        var rooms = await kit.ChatService.RoomsAsync(a, ChatBuckets.Trips, null, 30);
        var row = rooms.Items.Single(r => r.RoomId == room);
        Assert.Null(row.Preview);
        Assert.Equal(0, row.Unread);
        Assert.Equal(0, rooms.Unread.Trips);
        var tripRoom = await kit.ChatService.TripRoomAsync(a, trip);
        Assert.Null(tripRoom!.Preview);
        Assert.Equal(0, tripRoom.Unread);

        // A member with no block still sees the line and counts it.
        var other = await kit.ChatService.TripRoomAsync(c, trip);
        Assert.NotNull(other!.Preview);
        Assert.Contains("call me tonight", other.Preview);
        Assert.Equal(1, other.Unread);
        Assert.Equal(1, (await kit.ChatService.RoomsAsync(c, ChatBuckets.Trips, null, 30)).Unread.Trips);
    }

    [IntegrationFact]
    public async Task Chat_start_waits_at_most_one_second_for_the_sender_lock_and_answers_429()
    {
        Guid me, him;
        await using (var ctx = CreateContext())
        {
            me = await OutingJoinKit.SeekerAsync(ctx);
            him = await OutingJoinKit.SeekerAsync(ctx);
        }
        await using var holder = CreateContext();
        await using var tx = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({BuddyPairs.SenderLockKey(me)}, 0))");

        await using var ctx2 = CreateContext();
        var clock = Stopwatch.StartNew();
        var result = await new OutingJoinKit(ctx2).ChatService.StartAsync(me, him, Guid.NewGuid(), "Hello there");
        Assert.Equal(SocialErrorTypes.TooManyRequests, result.ErrorType);
        Assert.InRange(clock.ElapsedMilliseconds, 800, 2500);
    }

    [IntegrationFact]
    public async Task Send_mode_change_waits_at_most_one_second_for_the_room_and_answers_429()
    {
        Guid owner, room;
        await using (var ctx = CreateContext())
        {
            owner = await OutingJoinKit.SeekerAsync(ctx);
            var trip = await OutingJoinKit.OutingAsync(ctx, owner);
            room = await ctx.Set<ChatRoom>().Where(r => r.TripId == trip).Select(r => r.Id).SingleAsync();
        }
        await using var holder = CreateContext();
        await using var tx = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"ChatRooms\" WHERE \"Id\" = {room} FOR UPDATE");

        await using var ctx2 = CreateContext();
        var clock = Stopwatch.StartNew();
        var result = await new OutingJoinKit(ctx2).ChatService.SetSendModeAsync(owner, room, true);
        Assert.Equal(SocialErrorTypes.TooManyRequests, result.ErrorType);
        Assert.InRange(clock.ElapsedMilliseconds, 800, 2500);
    }
}
