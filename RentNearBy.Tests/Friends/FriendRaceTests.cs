using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// Races under the sender and pair advisory locks: one friendship from crossing sends; never more than the cap.
public class FriendRaceTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        await ctx.Users.Where(u => ids.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-10)));
        return ids;
    }

    private async Task<string?> SendAsync(Guid from, Guid to, bool plus)
    {
        await using var ctx = CreateContext();
        return (await new FriendKit(ctx, plus).Requests.SendAsync(from, to, FriendRequestSources.Profile, Guid.NewGuid())).ErrorType;
    }

    [IntegrationFact]
    public async Task Parallel_crossing_sends_make_one_friendship_with_two_rows()
    {
        var p = await PeopleAsync(2);
        await Task.WhenAll(SendAsync(p[0], p[1], false), SendAsync(p[1], p[0], false));
        await using var ctx = CreateContext();
        Assert.Equal(2, await ctx.Set<Friendship>().CountAsync(f => (f.UserId == p[0] && f.FriendUserId == p[1]) || (f.UserId == p[1] && f.FriendUserId == p[0])));
        Assert.Equal(1, await ctx.Set<UserProfile>().Where(x => x.UserId == p[0]).Select(x => x.FriendCount).SingleAsync());
        Assert.Equal(1, await ctx.Set<UserProfile>().Where(x => x.UserId == p[1]).Select(x => x.FriendCount).SingleAsync());
    }

    [IntegrationFact]
    public async Task Twenty_parallel_sends_pass_exactly_the_daily_max()
    {
        var p = await PeopleAsync(21);
        var results = await Task.WhenAll(p.Skip(1).Select(t => SendAsync(p[0], t, plus: true)));
        Assert.Equal(10, results.Count(r => r is null));
        Assert.All(results.Where(r => r is not null), r => Assert.Equal(FriendErrorTypes.FriendDailyLimit, r));
        await using var ctx = CreateContext();
        Assert.Equal(10, await ctx.Set<FriendRequest>().CountAsync(r => r.FromUserId == p[0]));
    }

    // VR2-11: the receiver has 99 waiting requests; eight people send at the same moment. One gets the last place.
    [IntegrationFact]
    public async Task Parallel_sends_to_one_receiver_never_pass_the_waiting_cap()
    {
        var receiver = (await PeopleAsync(1))[0];
        await using (var seed = CreateContext())
        {
            var waiting = await BuddySeed.UsersAsync(seed, FriendLimits.MaxPendingReceived - 1);
            foreach (var s in waiting) await RentNearBy.Tests.Support.Friends.FriendSeed.RequestsAsync(seed, s, [receiver]);
        }
        var senders = await PeopleAsync(8);
        var results = await Task.WhenAll(senders.Select(s => SendAsync(s, receiver, plus: false)));
        Assert.Equal(1, results.Count(r => r is null));
        Assert.All(results.Where(r => r is not null), r => Assert.Equal(FriendErrorTypes.CannotAddNow, r));
        await using var ctx = CreateContext();
        Assert.Equal(FriendLimits.MaxPendingReceived, await ctx.Set<FriendRequest>()
            .CountAsync(r => r.ToUserId == receiver && r.Status == FriendRequestStatuses.Pending && r.ExpiresAt > DateTime.UtcNow));
    }

    // The sender's key and the receiver's key go in one sorted statement, before the pair lock (no second lock family).
    [Fact]
    public void A_send_locks_the_sender_and_the_receiver_key_in_one_statement_before_the_pair()
    {
        var root = RentNearBy.Tests.Support.Outings.OutingModel.Root;
        var service = File.ReadAllText(Path.Combine(root, "RentNearBy.Infrastructure", "Services", "Friends", "FriendRequestService.cs"));
        var both = service.IndexOf("BuddyLocks.LockSenderAndReceiverAsync(db, callerId, toUserId, c)", StringComparison.Ordinal);
        var pair = service.IndexOf("BuddyLocks.LockPairAsync(db, callerId, toUserId, c)", StringComparison.Ordinal);
        Assert.True(both > 0 && both < pair);
        Assert.True(pair < service.IndexOf("SqlQueryRaw<SendState>(SendStateSql", StringComparison.Ordinal));
        Assert.DoesNotContain("LockSenderAsync(", service);
        var locks = File.ReadAllText(Path.Combine(root, "RentNearBy.Infrastructure", "Services", "Buddy", "BuddyLocks.cs"));
        Assert.Contains("LockKeysAsync(db, [BuddyPairs.SenderLockKey(senderId), BuddyPairs.SenderLockKey(receiverId)], ct)", locks);
    }
}
