using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Nudges;

// Needs RENTNEARBY_TEST_DB; skipped without it. The daily views and Sunday friend request jobs end to end: one bell row and one
// outbox push per eligible traveller, never twice after a restart or from a second instance, nothing for the others.
public class NudgeJobsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    // Today 08:30 IST: the rows written now are never older than today 08:00 when the test runs later in the day; the
    // notice upsert compares the database clock with this cutoff, so the cutoff is taken from today.
    private static DateOnly Today => IstTime.TodayIst(DateTime.UtcNow);

    private static DateOnly NextSunday => Today.AddDays(((int)DayOfWeek.Sunday - (int)Today.DayOfWeek + 7) % 7);

    private static ProfileViewsDailyJob Views(ApplicationDbContext ctx, DateTime utc)
        => new(ctx, new NoticeWriter(ctx), new NudgeClock(utc), NullLogger<ProfileViewsDailyJob>.Instance);

    private static FriendRequestsWaitingJob Friends(ApplicationDbContext ctx, DateTime utc)
        => new(ctx, new NoticeWriter(ctx), new NudgeClock(utc), NullLogger<FriendRequestsWaitingJob>.Instance);

    private async Task<Guid> PersonAsync(bool token = true, bool active = true, bool notifyViews = true, bool notifyFriends = true)
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, notifyProfileViews: notifyViews, notifyFriends: notifyFriends);
        if (token)
        {
            ctx.DeviceTokens.Add(new DeviceToken { Id = Guid.NewGuid(), UserId = id, Token = "t-" + id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }
        if (!active) await ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        return id;
    }

    private async Task ViewedAsync(Guid user, DateOnly day, int count)
    {
        await using var ctx = CreateContext();
        ctx.Set<ProfileViewDay>().Add(new ProfileViewDay { ViewedUserId = user, Day = day, Count = count });
        await ctx.SaveChangesAsync();
    }

    private async Task<(int Notices, int Pushes, int? Amount)> ToldAsync(Guid user, string kind, string keyPrefix)
    {
        await using var ctx = CreateContext();
        var rows = await ctx.Set<UserNotice>().AsNoTracking().Where(n => n.UserId == user && n.Kind == kind).ToListAsync();
        var prefix = $"{keyPrefix}:{user:N}:";
        var pushes = await ctx.OutboxMessages.CountAsync(o => o.Key.StartsWith(prefix));
        return (rows.Count, pushes, rows.SingleOrDefault()?.Amount);
    }

    [IntegrationFact]
    public async Task Views_one_push_a_day_through_restarts_and_nothing_for_the_others()
    {
        var yesterday = Today.AddDays(-1);
        var told = await PersonAsync();
        var noViews = await PersonAsync();
        var zero = await PersonAsync();
        var inactive = await PersonAsync(active: false);
        var off = await PersonAsync(notifyViews: false);
        var noToken = await PersonAsync(token: false);
        var older = await PersonAsync();
        await ViewedAsync(told, yesterday, 3);
        await ViewedAsync(told, yesterday.AddDays(-1), 9);
        await ViewedAsync(zero, yesterday, 0);
        await ViewedAsync(inactive, yesterday, 2);
        await ViewedAsync(off, yesterday, 2);
        await ViewedAsync(noToken, yesterday, 2);
        await ViewedAsync(older, yesterday.AddDays(-1), 2);
        var morning = IstTime.AtUtc(Today, 8, 5);

        // Two instances at once, then a restart later in the window.
        await using (var a = CreateContext())
        await using (var b = CreateContext())
            await Task.WhenAll(Views(a, morning).RunAsync(CancellationToken.None), Views(b, morning).RunAsync(CancellationToken.None));
        await using (var c = CreateContext())
            await c.Set<UserNotice>().Where(n => n.UserId == told).ExecuteUpdateAsync(s => s.SetProperty(n => n.UpdatedAt, morning));
        await using (var c = CreateContext()) await Views(c, morning.AddHours(1)).RunAsync(CancellationToken.None);

        Assert.Equal((1, 1, (int?)3), await ToldAsync(told, NoticeKinds.ProfileViewsDaily, "pview"));
        await using (var c = CreateContext())
            Assert.Equal(3, Assert.Single((await new NoticeReader(c).TabPageAsync(told, "all", null, 20)).Items).Count);
        foreach (var user in new[] { noViews, zero, inactive, off, noToken, older })
            Assert.Equal((0, 0, (int?)null), await ToldAsync(user, NoticeKinds.ProfileViewsDaily, "pview"));
    }

    [IntegrationFact]
    public async Task Views_next_day_updates_the_same_row_unread_and_pushes_again_and_late_start_sends_nothing()
    {
        var user = await PersonAsync();
        await ViewedAsync(user, Today.AddDays(-1), 1);
        await using (var c = CreateContext()) Assert.Equal(0, await Views(c, IstTime.AtUtc(Today, 12)).RunAsync(CancellationToken.None));
        Assert.Equal((0, 0, (int?)null), await ToldAsync(user, NoticeKinds.ProfileViewsDaily, "pview"));

        await using (var c = CreateContext()) await Views(c, IstTime.AtUtc(Today, 8)).RunAsync(CancellationToken.None);
        var servedAt = IstTime.AtUtc(Today, 8);
        await using (var c = CreateContext())
            await c.Set<UserNotice>().Where(n => n.UserId == user).ExecuteUpdateAsync(s => s
                .SetProperty(n => n.ReadAt, DateTime.UtcNow).SetProperty(n => n.UpdatedAt, servedAt));
        await ViewedAsync(user, Today, 5);
        await using (var c = CreateContext()) await Views(c, IstTime.AtUtc(Today.AddDays(1), 8)).RunAsync(CancellationToken.None);

        Assert.Equal((1, 2, (int?)5), await ToldAsync(user, NoticeKinds.ProfileViewsDaily, "pview"));
        await using var check = CreateContext();
        Assert.Null((await check.Set<UserNotice>().SingleAsync(n => n.UserId == user)).ReadAt);
    }

    [IntegrationFact]
    public async Task Friends_sunday_counts_live_pending_requests_once()
    {
        var told = await PersonAsync();
        var off = await PersonAsync(notifyFriends: false);
        var noToken = await PersonAsync(token: false);
        var inactive = await PersonAsync(active: false);
        var none = await PersonAsync();
        var a = await PersonAsync();
        var b = await PersonAsync();
        var gone = await PersonAsync(active: false);
        var blocked = await PersonAsync();
        var declined = await PersonAsync();
        await using (var seed = CreateContext())
        {
            foreach (var from in new[] { a, b, gone, blocked }) await FriendSeed.RequestsAsync(seed, from, [told]);
            await FriendSeed.RequestsAsync(seed, declined, [told, none], FriendRequestStatuses.Declined);
            await FriendSeed.RequestsAsync(seed, a, [off, noToken, inactive]);
            seed.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = told, BlockedId = blocked, CreatedAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }
        var sunday = IstTime.AtUtc(NextSunday, 11, 10);

        await using (var c = CreateContext()) await Friends(c, sunday).RunAsync(CancellationToken.None);
        await using (var c = CreateContext())
            await c.Set<UserNotice>().Where(n => n.UserId == told).ExecuteUpdateAsync(s => s.SetProperty(n => n.UpdatedAt, sunday));
        await using (var c = CreateContext()) await Friends(c, sunday.AddHours(1)).RunAsync(CancellationToken.None);

        Assert.Equal((1, 1, (int?)2), await ToldAsync(told, NoticeKinds.FriendReqWaiting, "friendwait"));
        await using (var c = CreateContext())
            Assert.Equal(2, Assert.Single((await new NoticeReader(c).TabPageAsync(told, "requests", null, 20)).Items).Count);
        foreach (var user in new[] { off, noToken, inactive, none })
            Assert.Equal((0, 0, (int?)null), await ToldAsync(user, NoticeKinds.FriendReqWaiting, "friendwait"));
    }

    [IntegrationFact]
    public async Task The_page_is_keyset_and_every_traveller_of_it_is_told()
    {
        var users = new List<Guid>();
        for (var i = 0; i < 3; i++) users.Add(await PersonAsync());
        foreach (var u in users) await ViewedAsync(u, Today.AddDays(-1), 1);
        await using var ctx = CreateContext();
        var first = await ctx.Database.SqlQueryRaw<NudgeRow>(ProfileViewsDailyJob.PageSql,
            SocialSql.Date("day", Today.AddDays(-1)), SocialSql.Uuid("after", Guid.Empty), SocialSql.Int("take", 2)).ToListAsync();
        var rest = await ctx.Database.SqlQueryRaw<NudgeRow>(ProfileViewsDailyJob.PageSql,
            SocialSql.Date("day", Today.AddDays(-1)), SocialSql.Uuid("after", first[^1].UserId), SocialSql.Int("take", 1000)).ToListAsync();
        Assert.Equal(2, first.Count);
        Assert.All(users, u => Assert.Contains(first.Concat(rest), r => r.UserId == u));
        Assert.Empty(first.Select(r => r.UserId).Intersect(rest.Select(r => r.UserId)));
    }

    [IntegrationFact]
    public async Task Friends_waiting_row_counts_live_and_goes_when_no_request_is_left()
    {
        var told = await PersonAsync();
        var a = await PersonAsync();
        var b = await PersonAsync();
        List<Guid> ids;
        await using (var seed = CreateContext())
        {
            ids = await FriendSeed.RequestsAsync(seed, a, [told]);
            ids.AddRange(await FriendSeed.RequestsAsync(seed, b, [told]));
        }
        await using (var c = CreateContext()) await Friends(c, IstTime.AtUtc(NextSunday, 11, 10)).RunAsync(CancellationToken.None);
        Assert.Equal((1, 1, (int?)2), await ToldAsync(told, NoticeKinds.FriendReqWaiting, "friendwait"));

        await using (var c = CreateContext())
        {
            await c.Set<FriendRequest>().Where(r => r.Id == ids[0]).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, FriendRequestStatuses.Accepted));
            Assert.Equal(1, Assert.Single((await new NoticeReader(c).TabPageAsync(told, "requests", null, 20)).Items
                .Where(i => i.Kind == NoticeKinds.FriendReqWaiting)).Count);
        }
        await using (var c = CreateContext())
        {
            await c.Set<FriendRequest>().Where(r => r.Id == ids[1]).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, FriendRequestStatuses.Declined));
            await FriendDb.DeleteRequestNoticesAsync(c, [told], CancellationToken.None);
        }
        Assert.Equal(0, (await ToldAsync(told, NoticeKinds.FriendReqWaiting, "friendwait")).Notices);
    }
}
