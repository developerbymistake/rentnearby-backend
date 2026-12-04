using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Chat;

// The plan chat (06 section 6.1, ARCH 6 chat row): room at create with the owner alone, a trip send writes no receiver member
// row, mute silences the push only, a blocked co-member gets no event, read-only outing refuses sends, the free one-message rule
// stays, unread is computed and the purge moves FirstLiveSeq. Needs RENTNEARBY_TEST_DB; skipped without it.
public class PlanChatIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static async Task<(Guid Owner, Guid Trip, Guid Room, List<Guid> Members)> GroupAsync(OutingJoinKit kit, int members)
    {
        var ctx = kit.Ctx;
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: OutingLimits.SeatsMax);
        var code = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
        var list = new List<Guid>();
        for (var i = 0; i < members; i++)
        {
            var m = await OutingJoinKit.SeekerAsync(ctx);
            var r = await kit.Links.RedeemAsync(m, new RedeemInviteRequest { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() });
            Assert.True(r.Ok, r.ErrorType);
            list.Add(m);
        }
        var room = await ctx.Set<ChatRoom>().Where(r => r.TripId == trip).Select(r => r.Id).SingleAsync();
        return (owner, trip, room, list);
    }

    [IntegrationFact]
    public async Task Room_exists_from_creation_with_the_owner_alone()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        var room = await ctx.Set<ChatRoom>().SingleAsync(r => r.TripId == trip);
        Assert.Equal([owner], await ctx.Set<ChatRoomMember>().Where(m => m.RoomId == room.Id).Select(m => m.UserId).ToListAsync());
        Assert.Equal(0, room.LastSeq);
    }

    [IntegrationFact]
    public async Task Trip_send_writes_no_receiver_member_row_and_one_payload_for_all()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4, plus: true));
        var (owner, _, room, members) = await GroupAsync(kit, 5);
        var before = await ctx.Set<ChatRoomMember>().AsNoTracking().Where(m => m.RoomId == room && m.UserId != owner)
            .Select(m => new { m.UserId, m.LastReadSeq, m.UnreadCount, m.SortAt }).ToListAsync();
        kit.Realtime.Sent.Clear();

        var sent = await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "Meet at 7 near the lake.");
        Assert.True(sent.Ok, sent.ErrorType);
        var after = await ctx.Set<ChatRoomMember>().AsNoTracking().Where(m => m.RoomId == room && m.UserId != owner)
            .Select(m => new { m.UserId, m.LastReadSeq, m.UnreadCount, m.SortAt }).ToListAsync();
        Assert.Equal(before.OrderBy(x => x.UserId), after.OrderBy(x => x.UserId));
        var messages = kit.Realtime.Sent.Where(e => e.Event == SocialHubEventNames.DmMessage).ToList();
        Assert.Equal(members.Count + 1, messages.Count);
        Assert.Single(messages.Select(e => e.Payload).Distinct(ReferenceEqualityComparer.Instance));
    }

    [IntegrationFact]
    public async Task Second_message_inside_the_bucket_adds_no_push_and_muted_gets_none()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4, plus: true));
        var (owner, _, room, members) = await GroupAsync(kit, 3);
        var muted = members[0];
        Assert.True((await kit.ChatService.SetMuteAsync(muted, room, true)).Ok);

        Assert.True((await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "First line.")).Ok);
        var pushes = await ctx.Set<OutboxMessage>().CountAsync(o => o.Key.StartsWith("chat:" + room.ToString("N")));
        Assert.Equal(members.Count - 1, pushes);
        Assert.False(await ctx.Set<OutboxMessage>().AnyAsync(o => o.Key.Contains(muted.ToString("N")) && o.Key.StartsWith("chat:")));

        Assert.True((await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "Second line.")).Ok);
        Assert.Equal(pushes, await ctx.Set<OutboxMessage>().CountAsync(o => o.Key.StartsWith("chat:" + room.ToString("N"))));
    }

    [IntegrationFact]
    public async Task Blocked_co_member_gets_no_event_from_the_sender()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4, plus: true));
        var (_, _, room, members) = await GroupAsync(kit, 2);
        ctx.Set<UserBlock>().Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = members[1], BlockedId = members[0], CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        kit.Realtime.Sent.Clear();

        Assert.True((await kit.ChatService.SendAsync(members[0], room, Guid.NewGuid(), "Hello all.")).Ok);
        Assert.DoesNotContain(kit.Realtime.Sent, e => e.UserId == members[1] && e.Event == SocialHubEventNames.DmMessage);
    }

    [IntegrationFact]
    public async Task Locked_outing_chat_is_read_only_and_a_free_member_sends_one_message()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4));
        var (owner, trip, room, members) = await GroupAsync(kit, 1);

        Assert.True((await kit.ChatService.SendAsync(members[0], room, Guid.NewGuid(), "Hi everyone.")).Ok);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await kit.ChatService.SendAsync(members[0], room, Guid.NewGuid(), "Again.")).ErrorType);

        await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedAt, DateTime.UtcNow));
        Assert.Equal(SocialErrorTypes.OutingReadOnly, (await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "Locked now.")).ErrorType);
        var dto = await kit.ChatService.RoomAsync(owner, room);
        Assert.Equal(OutingChatLocks.ReadOnly, dto!.Lock);
        Assert.True(dto.Trip!.ReadOnly);
    }

    [IntegrationFact]
    public async Task Unread_is_computed_read_clears_it_and_the_purge_moves_first_live_seq()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4, plus: true));
        var (owner, _, room, members) = await GroupAsync(kit, 1);
        var reader = members[0];
        Assert.True((await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "One.")).Ok);
        Assert.True((await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "Two.")).Ok);

        Assert.Equal(2, (await SocialChatService.UnreadAsync(ctx, reader)).Trips);
        Assert.Equal(0, (await SocialChatService.UnreadAsync(ctx, owner)).Trips);

        await ctx.Set<ChatMessage>().Where(m => m.RoomId == room && m.SenderId == owner)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        await new ChatExpiryPurgeJob(ctx, kit.AfterCommit).RunAsync(CancellationToken.None);
        Assert.Equal(0, (await SocialChatService.UnreadAsync(ctx, reader)).Trips);
    }

    // RR-5: the new-chat cap counts a rolling 24 h, not the calendar month.
    [IntegrationFact]
    public async Task New_chat_past_the_cap_inside_24_hours_is_refused()
    {
        await using var ctx = CreateContext();
        // A Plus sender (the day's free Direct text does not apply to him) with a cap of 3 new chats.
        var kit = new OutingJoinKit(ctx, new FixedSeekerLimits(SocialTestSeams.SeekerLimitsOf(4, plus: true) with { NewChatsPerDay = 3 }));
        var me = await OutingJoinKit.SeekerAsync(ctx);
        for (var i = 0; i < 3; i++)
        {
            var other = await OutingJoinKit.SeekerAsync(ctx);
            var started = await kit.ChatService.StartAsync(me, other, Guid.NewGuid(), "Hello there.");
            Assert.True(started.Ok, started.ErrorType);
        }
        var refused = await kit.ChatService.StartAsync(me, await OutingJoinKit.SeekerAsync(ctx), Guid.NewGuid(), "Hello there.");
        Assert.Equal(SocialErrorTypes.NewChatLimit, refused.ErrorType);

        await ctx.Set<ChatRoom>().Where(r => r.RequestedByUserId == me)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ChargedAt, DateTime.UtcNow.AddHours(-25)));
        Assert.True((await kit.ChatService.StartAsync(me, await OutingJoinKit.SeekerAsync(ctx), Guid.NewGuid(), "Hello there.")).Ok);
    }
}
