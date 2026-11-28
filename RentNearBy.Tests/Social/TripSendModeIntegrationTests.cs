using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// I-39: PUT /social/chat/rooms/{roomId}/send-mode. Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it.
public class TripSendModeIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx, bool plus = true, RecordingSocialRealtime? realtime = null)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx, realtime);
        return new(ctx, SocialTestSeams.Limits(10, plus), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit));
    }

    private static TripInviteService Invites(ApplicationDbContext ctx)
    {
        var ac = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, new NoticeWriter(ctx), new RecordingLiveHints(), TimeProvider.System, NullLogger<TripInviteService>.Instance,
            SocialTestSeams.Limits(10), SocialTestSeams.GroupChat(ctx, ac), ac);
    }

    private async Task<(Guid Owner, Guid Member, Guid Late, Guid LateInvite, Guid Stranger, Guid Room)> RoomAsync()
    {
        Guid owner, member, late, stranger, trip, invite, lateInvite;
        await using (var ctx = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(ctx, 4);
            (owner, member, late, stranger) = (p[0], p[1], p[2], p[3]);
            trip = await BuddySeed.TripAsync(ctx, owner);
            var invites = await BuddySeed.MembersAsync(ctx, trip, owner, [member, late], TripMemberStatuses.Invited);
            (invite, lateInvite) = (invites[0], invites[1]);
            foreach (var u in p) await SocialSeed.ProfileAsync(ctx, u); // batch-loop: four people
        }
        await using (var ctx = CreateContext()) Assert.True((await Invites(ctx).AcceptAsync(invite, member)).Ok);
        await using var read = CreateContext();
        var room = (await read.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.TripId == trip && r.Kind == ChatKinds.Trip)).Id;
        return (owner, member, late, lateInvite, stranger, room);
    }

    private async Task<int> LinesAsync(Guid room)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<ChatMessage>().CountAsync(m => m.RoomId == room && m.SystemKind == ChatSystemKinds.SendMode);
    }

    [IntegrationFact]
    public async Task Only_me_writes_one_line_and_tells_every_live_member()
    {
        var (owner, member, _, _, _, room) = await RoomAsync();
        var realtime = new RecordingSocialRealtime();
        await using var ctx = CreateContext();
        var set = await Chat(ctx, realtime: realtime).SetSendModeAsync(owner, room, true);
        Assert.True(set.Ok, set.ErrorType);
        Assert.Equal((true, true, ChatLocks.None), (set.Value!.Trip!.OnlyOwnerSends, set.Value.Trip.IsOwner, set.Value.Lock));
        Assert.Equal(1, await LinesAsync(room));
        var line = await ctx.Set<ChatMessage>().AsNoTracking().SingleAsync(m => m.RoomId == room && m.SystemKind == ChatSystemKinds.SendMode);
        Assert.EndsWith("changed who can send messages", line.Body);
        var told = realtime.Sent.Where(e => e.Event == SocialHubEventNames.DmRoomSettings).Select(e => e.UserId).OrderBy(x => x);
        Assert.Equal(new[] { owner, member }.OrderBy(x => x), told);
    }

    [IntegrationFact]
    public async Task A_member_send_is_refused_and_stores_nothing_while_the_owner_still_sends()
    {
        var (owner, member, _, _, _, room) = await RoomAsync();
        await using var ctx = CreateContext();
        Assert.True((await Chat(ctx).SetSendModeAsync(owner, room, true)).Ok);
        var before = await ctx.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.Id == room);

        var refused = await Chat(ctx).SendAsync(member, room, Guid.NewGuid(), "Can I say something?");
        Assert.Equal(SocialErrorTypes.OnlyOwnerSends, refused.ErrorType);
        Assert.Equal(before.LastSeq, (await ctx.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.Id == room)).LastSeq);
        Assert.False(await ctx.Set<ChatMessage>().AnyAsync(m => m.RoomId == room && m.SenderId == member));
        Assert.Equal(0, (await ctx.Set<ChatRoomMember>().AsNoTracking().SingleAsync(m => m.RoomId == room && m.UserId == member)).SentCount);

        Assert.True((await Chat(ctx, plus: true).SendAsync(owner, room, Guid.NewGuid(), "Meet at 7")).Ok);
        var view = await Chat(ctx).RoomAsync(member, room);
        Assert.Equal((ChatLocks.OwnerOnly, false, false), (view!.Lock, view.CanSend, view.Trip!.IsOwner));
        Assert.Equal(SocialRules.FirstName(view.Trip.OwnerName), view.Trip.OwnerName);
    }

    [IntegrationFact]
    public async Task Only_the_trip_owner_may_change_it()
    {
        var (owner, member, _, _, stranger, room) = await RoomAsync();
        await using var ctx = CreateContext();
        Assert.Equal(SocialErrorTypes.NotAllowed, (await Chat(ctx).SetSendModeAsync(member, room, true)).ErrorType);
        Assert.Equal(SocialErrorTypes.RoomNotFound, (await Chat(ctx).SetSendModeAsync(stranger, room, true)).ErrorType);
        var direct = (await Chat(ctx).StartAsync(owner, stranger, Guid.NewGuid(), "Hi, same trip?")).Value!.Room.RoomId;
        Assert.Equal(SocialErrorTypes.NotAllowed, (await Chat(ctx).SetSendModeAsync(owner, direct, true)).ErrorType);
        Assert.Equal(0, await LinesAsync(room));
    }

    [IntegrationFact]
    public async Task The_same_value_twice_writes_no_second_line()
    {
        var (owner, _, _, _, _, room) = await RoomAsync();
        await using var ctx = CreateContext();
        Assert.True((await Chat(ctx).SetSendModeAsync(owner, room, true)).Ok);
        var again = await Chat(ctx).SetSendModeAsync(owner, room, true);
        Assert.True(again.Ok, again.ErrorType);
        Assert.Equal(1, await LinesAsync(room));
        Assert.True((await Chat(ctx).SetSendModeAsync(owner, room, false)).Ok);  // back to Everyone: the second line
        Assert.True((await Chat(ctx).SetSendModeAsync(owner, room, false)).Ok);
        Assert.Equal(2, await LinesAsync(room));
    }

    [IntegrationFact]
    public async Task Back_to_everyone_the_member_sends_under_the_plus_rule()
    {
        var (owner, member, _, _, _, room) = await RoomAsync();
        await using var ctx = CreateContext();
        Assert.True((await Chat(ctx).SetSendModeAsync(owner, room, true)).Ok);
        Assert.True((await Chat(ctx).SetSendModeAsync(owner, room, false)).Ok);
        Assert.Equal(ChatLocks.None, (await Chat(ctx, plus: false).RoomAsync(member, room))!.Lock);
        Assert.True((await Chat(ctx, plus: false).SendAsync(member, room, Guid.NewGuid(), "Hello all")).Ok);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, plus: false).SendAsync(member, room, Guid.NewGuid(), "Again")).ErrorType);
    }

    [IntegrationFact]
    public async Task A_member_who_joins_while_only_me_is_on_reads_only()
    {
        var (owner, _, late, lateInvite, _, room) = await RoomAsync();
        await using (var ctx = CreateContext()) Assert.True((await Chat(ctx).SetSendModeAsync(owner, room, true)).Ok);
        await using (var ctx = CreateContext()) Assert.True((await Invites(ctx).AcceptAsync(lateInvite, late)).Ok);
        await using var read = CreateContext();
        var view = await Chat(read).RoomAsync(late, room);
        Assert.Equal((ChatLocks.OwnerOnly, false, true), (view!.Lock, view.CanSend, view.Trip!.OnlyOwnerSends));
    }
}
