using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// A person with 100 waiting received requests takes no new one (CannotAddNow), and the waiting cap of the sender holds.
public class FriendReceiverCapTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Hundred_waiting_received_requests_refuse_the_101st_with_CannotAddNow()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 2);
            foreach (var id in p) await SocialSeed.ProfileAsync(ctx, id);
            await ctx.Users.Where(u => p.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-10)));
            var senders = await BuddySeed.UsersAsync(ctx, FriendLimits.MaxPendingReceived);
            foreach (var s in senders) await FriendSeed.RequestsAsync(ctx, s, [p[1]]);
        }
        await using (var ctx = CreateContext())
        {
            var r = await new FriendKit(ctx).Requests.SendAsync(p[0], p[1], FriendRequestSources.Profile, Guid.NewGuid());
            Assert.Equal(FriendErrorTypes.CannotAddNow, r.ErrorType);
        }
    }

    [IntegrationFact]
    public async Task Twenty_waiting_sent_requests_refuse_with_FriendWaitingLimit_and_availableAt()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 2);
            foreach (var id in p) await SocialSeed.ProfileAsync(ctx, id);
            await ctx.Users.Where(u => p.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-10)));
            var targets = await BuddySeed.UsersAsync(ctx, FriendLimits.MaxWaitingSent);
            await FriendSeed.RequestsAsync(ctx, p[0], targets, age: TimeSpan.FromDays(2));
        }
        await using (var ctx = CreateContext())
        {
            var r = await new FriendKit(ctx, plus: true).Requests.SendAsync(p[0], p[1], FriendRequestSources.Profile, Guid.NewGuid());
            Assert.Equal(FriendErrorTypes.FriendWaitingLimit, r.ErrorType);
            Assert.Contains("\"availableAt\"", System.Text.Json.JsonSerializer.Serialize(r.ErrorData));
        }
    }
}
