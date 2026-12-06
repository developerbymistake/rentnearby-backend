using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Chat;

// T6: a hub send that timed out on the app is resent over REST with the same clientMessageId. Both paths run the same guard
// and the same service call, so the room holds exactly one message and both answers carry the same seq.
// Needs RENTNEARBY_TEST_DB (owner runs it on staging); skipped without it.
public class ChatIdempotencyIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10, plus: true), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx));
    }

    private async Task<(Guid Me, Guid Room)> RoomAsync()
    {
        await using var ctx = CreateContext();
        var p = await BuddySeed.UsersAsync(ctx, 2);
        foreach (var id in p) await SocialSeed.ProfileAsync(ctx, id);
        await FriendSeed.FriendsAsync(ctx, p[0], [p[1]]);
        var started = await Chat(ctx).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi");
        Assert.True(started.Ok, started.ErrorType);
        return (p[0], started.Value!.Room.RoomId);
    }

    // The path of ChatHub.DmSend and of the REST handler: permit first, then the service through the shared guard.
    private static async Task<long> SendLikeAsync(IRateLimitService limiter, ApplicationDbContext ctx, Guid me, Guid room, Guid cid)
    {
        var (permit, denied) = await SocialSendGuard.TakePermitAsync(limiter, SocialRateLimits.ChatSend(me), me, cid);
        Assert.Null(denied);
        var result = await SocialSendGuard.SendAsync(permit!, () => Chat(ctx).SendAsync(me, room, cid, "hello again"));
        Assert.True(result.Ok, result.ErrorType);
        return result.Value!.Seq;
    }

    [IntegrationFact]
    public async Task Hub_send_then_rest_resend_with_the_same_cid_stores_one_message()
    {
        var (me, room) = await RoomAsync();
        var cid = Guid.NewGuid();
        var limiter = new InMemoryRateLimitService();
        await using var hubCtx = CreateContext();
        await using var restCtx = CreateContext();
        var viaHub = await SendLikeAsync(limiter, hubCtx, me, room, cid);
        var viaRest = await SendLikeAsync(limiter, restCtx, me, room, cid);
        Assert.Equal(viaHub, viaRest);
        await using var check = CreateContext();
        Assert.Equal(1, await check.Set<ChatMessage>().AsNoTracking().CountAsync(m => m.RoomId == room && m.SenderId == me && m.ClientMessageId == cid));
    }

    [IntegrationFact]
    public async Task Parallel_hub_and_rest_sends_with_the_same_cid_store_one_message_with_one_seq()
    {
        var (me, room) = await RoomAsync();
        var cid = Guid.NewGuid();
        var limiter = new InMemoryRateLimitService();
        var seqs = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var ctx = CreateContext();
            return await SendLikeAsync(limiter, ctx, me, room, cid);
        }));
        Assert.Single(seqs.Distinct());
        await using var check = CreateContext();
        Assert.Equal(1, await check.Set<ChatMessage>().AsNoTracking().CountAsync(m => m.RoomId == room && m.ClientMessageId == cid));
    }
}
