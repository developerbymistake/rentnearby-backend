using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Chat;

public class TripReadTicksSqlTests
{
    private static string Sql(string name)
        => (string)typeof(SocialChatService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void Group_read_mark_is_the_lowest_of_the_other_live_members_on_the_messages_head_only()
    {
        var head = Sql("RoomHeadSql");
        Assert.Contains("min(t.\"LastReadSeq\")", head);
        Assert.Contains("t.\"UserId\" <> @me AND t.\"LeftAt\" IS NULL", head);
        Assert.DoesNotContain("COALESCE", head);
        Assert.DoesNotContain("min(t.\"LastReadSeq\")", SocialChatService.RoomSelect);
    }

    [Fact]
    public void Live_hint_floor_counts_live_members_only_and_both_writes_return_the_old_mark()
    {
        Assert.Contains("min(m.\"LastReadSeq\") OVER ()", Sql("TripReadFloorSql"));
        Assert.Contains("m.\"LeftAt\" IS NULL", Sql("TripReadFloorSql"));
        Assert.Contains("AS \"ReadBefore\"", Sql("ReadSql"));
        Assert.Contains("AS \"ReadBefore\"", Sql("CountSendSql"));
    }
}

// Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it.
public class TripReadTicksIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx, RecordingSocialRealtime? realtime = null)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx, realtime);
        return new(ctx, SocialTestSeams.Limits(10, true), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx));
    }

    private static RentNearBy.Tests.Outings.Join.OutingJoinKit Kit(ApplicationDbContext ctx) => new(ctx);

    private async Task<(Guid Owner, Guid Member, Guid Late, Guid LateInvite, Guid Trip, Guid Room)> RoomAsync()
    {
        Guid owner, member, late, trip, invite, lateInvite;
        await using (var ctx = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(ctx, 3);
            (owner, member, late) = (p[0], p[1], p[2]);
            trip = await BuddySeed.TripAsync(ctx, owner);
            var invites = await BuddySeed.MembersAsync(ctx, trip, owner, [member, late], TripMemberStatuses.Invited);
            (invite, lateInvite) = (invites[0], invites[1]);
            foreach (var u in p) await SocialSeed.ProfileAsync(ctx, u); // batch-loop: three people
        }
        await using (var ctx = CreateContext()) Assert.True((await Kit(ctx).Invites.AcceptAsync(invite, member)).Ok);
        await using var read = CreateContext();
        var room = (await read.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.TripId == trip && r.Kind == ChatKinds.Trip)).Id;
        return (owner, member, late, lateInvite, trip, room);
    }

    private async Task<long?> FloorAsync(Guid me, Guid room)
    {
        await using var ctx = CreateContext();
        return (await Chat(ctx).MessagesAsync(me, room, null, null, null)).Value!.PeerLastReadSeq;
    }

    private async Task<long> SendAsync(Guid me, Guid room, RecordingSocialRealtime? realtime = null)
    {
        await using var ctx = CreateContext();
        var sent = await Chat(ctx, realtime).SendAsync(me, room, Guid.NewGuid(), "Meet at 6");
        Assert.True(sent.Ok, sent.ErrorType);
        return sent.Value!.Seq;
    }

    private async Task<List<SocialHubEvent>> ReadAsync(Guid me, Guid room, long seq)
    {
        var realtime = new RecordingSocialRealtime();
        await using var ctx = CreateContext();
        Assert.True((await Chat(ctx, realtime).ReadAsync(me, room, seq)).Ok);
        return realtime.Sent.Where(e => e.Event == SocialHubEventNames.DmRead).ToList();
    }

    [IntegrationFact]
    public async Task A_message_is_read_when_every_other_current_member_read_it_and_the_others_are_told()
    {
        var (owner, member, late, lateInvite, _, room) = await RoomAsync();
        await using (var ctx = CreateContext()) Assert.True((await Kit(ctx).Invites.AcceptAsync(lateInvite, late)).Ok);
        var seq = await SendAsync(owner, room);

        Assert.True(await FloorAsync(owner, room) < seq);
        Assert.Empty(await ReadAsync(member, room, seq));
        Assert.True(await FloorAsync(owner, room) < seq);

        var told = await ReadAsync(late, room, seq);
        Assert.Equal(new[] { owner, member }.OrderBy(x => x), told.Select(e => e.UserId).OrderBy(x => x));
        Assert.Equal(seq, await FloorAsync(owner, room));
        Assert.Empty(await ReadAsync(late, room, seq));
    }

    [IntegrationFact]
    public async Task A_later_joiner_and_a_leaver_do_not_block_and_an_owner_alone_has_no_mark()
    {
        var (owner, member, late, lateInvite, trip, room) = await RoomAsync();
        var seq = await SendAsync(owner, room);
        await ReadAsync(member, room, seq);
        await using (var ctx = CreateContext()) Assert.True((await Kit(ctx).Invites.AcceptAsync(lateInvite, late)).Ok);
        Assert.True(await FloorAsync(owner, room) >= seq);

        var next = await SendAsync(owner, room);
        await ReadAsync(member, room, next);
        Assert.True(await FloorAsync(owner, room) < next);
        await using (var ctx = CreateContext()) Assert.True((await Kit(ctx).Members.LeaveAsync(trip, late)).Ok);
        Assert.True(await FloorAsync(owner, room) >= next);

        await using (var ctx = CreateContext()) Assert.True((await Kit(ctx).Members.LeaveAsync(trip, member)).Ok);
        Assert.Null(await FloorAsync(owner, room));
    }

    [IntegrationFact]
    public async Task A_reply_that_catches_the_sender_up_tells_the_others()
    {
        var (owner, member, _, _, _, room) = await RoomAsync();
        var seq = await SendAsync(owner, room);
        var realtime = new RecordingSocialRealtime();
        await SendAsync(member, room, realtime);
        var told = Assert.Single(realtime.Sent, e => e.Event == SocialHubEventNames.DmRead);
        Assert.Equal(owner, told.UserId);
        Assert.True(await FloorAsync(owner, room) >= seq);
    }
}
