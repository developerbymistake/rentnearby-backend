using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.SeekerOnly;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// I-37 Travel groups, My posts: GET /social/trips/mine = only my live posts, newest first. Needs RENTNEARBY_TEST_DB (PostGIS);
// skipped without it.
public class MyPostsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static PublicTripService Posts(ApplicationDbContext ctx) =>
        new(ctx, new UnitOfWork(ctx), new FakeCityCatalog(), SocialTestSeams.Limits(10, plus: true), new PublicTripReader(ctx, TimeProvider.System),
            SocialTestSeams.AfterCommit(ctx), new NoticeWriter(ctx), TimeProvider.System, NullLogger<PublicTripService>.Instance);

    private async Task<Guid> SeekerAsync()
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id);
        return id;
    }

    private async Task<Guid> PostAsync(Guid owner, DateTime publishedAt)
    {
        await using var ctx = CreateContext();
        var created = await Posts(ctx).CreateAsync(owner, new CreatePublicTripRequest
        {
            ClientTripId = Guid.NewGuid(), CityKeys = [FakeCityCatalog.Nainital], WhenKind = SocialRules.WhenKindWithin,
            WithinMonths = 2, Days = 3, JoinGender = JoinGenders.Anyone, Seats = 4, Text = "Easy hill walks and good food.",
        });
        Assert.True(created.Ok, created.ErrorType);
        var id = created.Value!.TripId;
        await ctx.Trips.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.PublishedAt, publishedAt));
        return id;
    }

    private async Task AskAsync(Guid trip, Guid owner, Guid requester, string status)
    {
        await using var ctx = CreateContext();
        ctx.Set<TripJoinRequest>().Add(new TripJoinRequest
        {
            Id = Guid.NewGuid(), TripId = trip, OwnerUserId = owner, RequesterId = requester, ClientRequestId = Guid.NewGuid(),
            Tier = 2, Status = status, CreatedAt = DateTime.UtcNow,
            EndedAt = status == JoinRequestStatuses.Waiting ? null : DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task BlockAsync(Guid blocker, Guid blocked)
    {
        await using var ctx = CreateContext();
        ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blocker, BlockedId = blocked, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
    }

    private async Task<TripMineDto> MineAsync(Guid me)
    {
        await using var ctx = CreateContext();
        return await new PublicTripReader(ctx, TimeProvider.System).MineAsync(me, default);
    }

    [IntegrationFact]
    public async Task Mine_lists_only_my_live_posts_newest_first()
    {
        var me = await SeekerAsync();
        var other = await SeekerAsync();
        var now = DateTime.UtcNow;
        var older = await PostAsync(me, now.AddDays(-3));
        var newer = await PostAsync(me, now.AddDays(-1));
        var othersPost = await PostAsync(other, now);
        var expired = await PostAsync(me, now.AddMonths(-3));                        // outside its 2 month window
        Guid notPublic;
        await using (var ctx = CreateContext()) notPublic = await BuddySeed.TripAsync(ctx, me);

        var mine = await MineAsync(me);

        Assert.Equal([newer, older], mine.Items.Select(i => i.TripId).ToList());
        Assert.All(mine.Items, i => Assert.True(i.IsMine));
        Assert.DoesNotContain(mine.Items, i => i.TripId == othersPost || i.TripId == expired || i.TripId == notPublic);
        Assert.Equal([othersPost], (await MineAsync(other)).Items.Select(i => i.TripId).ToList());
    }

    [IntegrationFact]
    public async Task Mine_counts_only_waiting_join_requests()
    {
        var me = await SeekerAsync();
        var post = await PostAsync(me, DateTime.UtcNow);
        await AskAsync(post, me, await SeekerAsync(), JoinRequestStatuses.Waiting);
        await AskAsync(post, me, await SeekerAsync(), JoinRequestStatuses.Waiting);
        await AskAsync(post, me, await SeekerAsync(), JoinRequestStatuses.Declined);
        await AskAsync(post, me, await SeekerAsync(), JoinRequestStatuses.Cancelled);
        // Not counted, like the join requests screen and the Home count: a requester I blocked, one who blocked me, a non-seeker.
        var iBlocked = await SeekerAsync();
        await AskAsync(post, me, iBlocked, JoinRequestStatuses.Waiting);
        await BlockAsync(me, iBlocked);
        var blockedMe = await SeekerAsync();
        await AskAsync(post, me, blockedMe, JoinRequestStatuses.Waiting);
        await BlockAsync(blockedMe, me);
        var driver = await SeekerAsync();
        await AskAsync(post, me, driver, JoinRequestStatuses.Waiting);
        await using (var ctx = CreateContext())
            await ctx.Users.Where(u => u.Id == driver).ExecuteUpdateAsync(s => s.SetProperty(u => u.RoleId, UserRoles.TaxiDriverId));

        var item = (await MineAsync(me)).Items.Single();
        Assert.Equal(post, item.TripId);
        Assert.Equal(2, item.WaitingRequests);
    }

    [IntegrationFact]
    public async Task Members_counts_other_joined_travellers_on_my_post_and_is_absent_for_others()
    {
        var me = await SeekerAsync();
        var a = await SeekerAsync();
        var b = await SeekerAsync();
        var post = await PostAsync(me, DateTime.UtcNow);
        await using (var ctx = CreateContext())
        {
            await BuddySeed.MembersAsync(ctx, post, me, [a]);
            await BuddySeed.MembersAsync(ctx, post, me, [b], TripMemberStatuses.Invited);
        }

        Assert.Equal(1, (await MineAsync(me)).Items.Single().Members);
        await using var read = CreateContext();
        var reader = new PublicTripReader(read, TimeProvider.System);
        Assert.Equal(1, (await reader.ByIdAsync(me, post, default))!.Members);
        Assert.Null((await reader.ByIdAsync(a, post, default))!.Members);
    }

    [IntegrationFact]
    public async Task Mine_is_empty_once_the_owner_is_no_active_seeker()
    {
        var me = await SeekerAsync();
        await PostAsync(me, DateTime.UtcNow);
        Assert.Single((await MineAsync(me)).Items);

        await using (var ctx = CreateContext())
            await ctx.Users.Where(u => u.Id == me).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        Assert.Empty((await MineAsync(me)).Items);
    }

    [IntegrationFact]
    public async Task Mine_is_empty_without_posts()
        => Assert.Empty((await MineAsync(await SeekerAsync())).Items);
}

// No database: the wire shape and the one statement behind GET /social/trips/mine.
public class MyPostsShapeTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Feed_answer_has_no_mine_key()
    {
        var json = JsonSerializer.Serialize(new TripFeedDto(), Web);
        Assert.DoesNotContain("\"mine\"", json);
        Assert.Contains("\"items\":[]", json);
    }

    [Fact]
    public void Mine_answer_is_items()
        => Assert.Equal("{\"items\":[]}", JsonSerializer.Serialize(new TripMineDto(), Web));

    [Fact]
    public void Mine_sql_reads_my_live_posts_newest_first()
    {
        Assert.Contains(PublicTripReader.LivePost("t"), PublicTripReader.MineSql);
        Assert.Contains("t.\"OwnerUserId\" = @me", PublicTripReader.MineSql);
        Assert.Contains("ORDER BY t.\"PublishedAt\" DESC, t.\"Id\" DESC", PublicTripReader.MineSql);
    }

    [Fact]
    public void Mine_waiting_count_uses_the_join_requests_screen_filter()
    {
        Assert.Contains(SocialSql.ActiveSeeker("wu"), PublicTripReader.MineSql);
        Assert.Contains(SocialSql.BlockedEitherWay("@me", "r.\"RequesterId\""), PublicTripReader.MineSql);
    }

    [Fact]
    public void Mine_route_is_seeker_only()
        => Assert.Contains(AuthPolicies.SeekerOnly, SeekerRouteTable.Route("GET /api/v1/social/trips/mine").Policies);
}
