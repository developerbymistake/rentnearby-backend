using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Social.Chat;

// The atomic claim-then-insert statement (DbChatPushClaim.ClaimPushSql) on a real PostgreSQL (RENTNEARBY_TEST_DB); skipped without one.
// Compiled, unrun locally: there is no local database.
public class ChatPushClaimIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> RoomAsync()
    {
        await using var ctx = CreateContext();
        var p = await BuddySeed.UsersAsync(ctx, 2);
        foreach (var id in p) await SocialSeed.ProfileAsync(ctx, id);
        await FriendSeed.FriendsAsync(ctx, p[0], [p[1]]);
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        var chat = new SocialChatService(ctx, SocialTestSeams.Limits(10, plus: true), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx));
        var started = await chat.StartAsync(p[0], p[1], Guid.NewGuid(), "Hi");
        Assert.True(started.Ok, started.ErrorType);
        return started.Value!.Room.RoomId;
    }

    [IntegrationFact]
    public async Task Parallel_claims_of_one_marker_write_the_pushes_exactly_once_and_remove_the_marker()
    {
        var room = await RoomAsync();
        const long seq = 900001;
        await using (var seed = CreateContext())
        {
            seed.Set<ChatPushPending>().Add(new ChatPushPending { RoomId = room, Seq = seq });
            await seed.SaveChangesAsync();
        }
        var push = SocialPushCopy.DirectMessage(Guid.NewGuid(), room, "Asha", 0, DateTime.UtcNow);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var ctx = CreateContext();
            return await new DbChatPushClaim(ctx).ClaimAndPushAsync(room, seq, [push], CancellationToken.None);
        }));

        Assert.Single(results, r => r);
        await using var check = CreateContext();
        Assert.Equal(1, await check.Set<OutboxMessage>().AsNoTracking().CountAsync(o => o.Key == push.Key));
        Assert.False(await check.Set<ChatPushPending>().AsNoTracking().AnyAsync(m => m.RoomId == room && m.Seq == seq));
    }

    [IntegrationFact]
    public async Task A_claim_without_a_marker_writes_nothing()
    {
        var room = await RoomAsync();
        var push = SocialPushCopy.DirectMessage(Guid.NewGuid(), room, "Asha", 0, DateTime.UtcNow);

        await using var ctx = CreateContext();
        Assert.False(await new DbChatPushClaim(ctx).ClaimAndPushAsync(room, 900002, [push], CancellationToken.None));

        await using var check = CreateContext();
        Assert.False(await check.Set<OutboxMessage>().AsNoTracking().AnyAsync(o => o.Key == push.Key));
    }
}
