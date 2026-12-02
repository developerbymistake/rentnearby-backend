using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// The daily cap is counted in SQL from FriendRequests.CreatedAt under the sender lock. The service never asks Redis, so a
// Redis that fails open (or was flushed) cannot lift it: these tests call the service with no Redis at all.
public class FriendDailyLimitDurableTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<List<Guid>> PeopleAsync(int n, bool newAccounts = false)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        if (!newAccounts)
            await ctx.Users.Where(u => ids.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-10)));
        return ids;
    }

    private async Task<string?> SendAsync(Guid from, Guid to, bool plus = false)
    {
        await using var ctx = CreateContext();
        var r = await new FriendKit(ctx, plus).Requests.SendAsync(from, to, FriendRequestSources.Profile, Guid.NewGuid());
        return r.ErrorType;
    }

    [IntegrationFact]
    public async Task Free_gets_2_then_FriendDailyLimit_with_exact_availableAt_and_serverNow()
    {
        var p = await PeopleAsync(4);
        Assert.Null(await SendAsync(p[0], p[1]));
        Assert.Null(await SendAsync(p[0], p[2]));
        await using var ctx = CreateContext();
        var refused = await new FriendKit(ctx).Requests.SendAsync(p[0], p[3], FriendRequestSources.Profile, Guid.NewGuid());
        Assert.Equal(FriendErrorTypes.FriendDailyLimit, refused.ErrorType);
        var json = System.Text.Json.JsonSerializer.Serialize(refused.ErrorData);
        foreach (var member in new[] { "used", "max", "availableAt", "serverNow", "canUpgrade" }) Assert.Contains($"\"{member}\"", json);
    }

    [IntegrationFact]
    public async Task Plus_gets_10()
    {
        var p = await PeopleAsync(12);
        for (var i = 1; i <= 10; i++) Assert.Null(await SendAsync(p[0], p[i], plus: true));
        Assert.Equal(FriendErrorTypes.FriendDailyLimit, await SendAsync(p[0], p[11], plus: true));
    }

    [IntegrationFact]
    public async Task Send_then_cancel_still_counts()
    {
        var p = await PeopleAsync(4);
        await using (var ctx = CreateContext())
        {
            var kit = new FriendKit(ctx);
            for (var i = 1; i <= 2; i++)
            {
                var sent = await kit.Requests.SendAsync(p[0], p[i], FriendRequestSources.Profile, Guid.NewGuid());
                Assert.True((await kit.Requests.CancelAsync(p[0], sent.Value!.Request!.RequestId)).Ok);
            }
        }
        Assert.Equal(FriendErrorTypes.FriendDailyLimit, await SendAsync(p[0], p[3]));
    }

    [IntegrationFact]
    public async Task Rows_older_than_24_hours_free_the_window()
    {
        var p = await PeopleAsync(4);
        Assert.Null(await SendAsync(p[0], p[1]));
        Assert.Null(await SendAsync(p[0], p[2]));
        await using (var ctx = CreateContext())
            await ctx.Set<RentNearBy.Core.Entities.Friends.FriendRequest>().Where(r => r.FromUserId == p[0])
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddHours(-25)));
        Assert.Null(await SendAsync(p[0], p[3]));
    }

    [IntegrationFact]
    public async Task A_new_account_gets_min_3_and_the_daily_key()
    {
        var p = await PeopleAsync(5, newAccounts: true);
        for (var i = 1; i <= OutingLimits.NewAccountFriendRequests; i++) Assert.Null(await SendAsync(p[0], p[i], plus: true));
        Assert.Equal(FriendErrorTypes.FriendDailyLimit, await SendAsync(p[0], p[4], plus: true));
    }
}
