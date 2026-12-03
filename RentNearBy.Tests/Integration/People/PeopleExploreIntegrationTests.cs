using System.Text.Json;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Integration.People;

public class PeopleExploreIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> ViewerAsync()
    {
        await using var ctx = CreateContext();
        return await PeopleKit.PersonAsync(ctx);
    }

    private async Task<List<Guid>> OrderedAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = new List<Guid>();
        for (var i = 0; i < n; i++)
        {
            var day = PeopleKit.Today.AddDays(-i);
            ids.Add(await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = day, name: "Explore" + i));
        }
        return ids;
    }

    private async Task<FriendExploreDto> ExploreAsync(Guid viewer, IEnumerable<Guid> pool, bool open)
    {
        await using var ctx = CreateContext();
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, pool));
        return await PeopleKit.Reader(Db, ctx, store).ExploreAsync(PeopleKit.Viewer(viewer, peopleSearch: open));
    }

    [IntegrationTheory]
    [InlineData(0, 0, 0)]
    [InlineData(3, 3, 0)]
    [InlineData(8, 5, 3)]
    [InlineData(14, 5, 5)]
    public async Task A_free_viewer_gets_the_five_latest_active_and_a_count(int people, int shown, int locked)
    {
        var viewer = await ViewerAsync();
        var ordered = await OrderedAsync(people);
        var answer = await ExploreAsync(viewer, ordered.AsEnumerable().Reverse(), open: false);
        Assert.Equal(ordered.Take(shown), answer.Items.Select(i => i.UserId));
        Assert.Equal(locked, answer.LockedCount);
        var json = JsonSerializer.Serialize(answer, OutingModel.Wire);
        foreach (var id in ordered.Skip(shown)) Assert.DoesNotContain(id.ToString(), json);
    }

    [IntegrationFact]
    public async Task An_open_viewer_gets_all_ten_latest_active_first()
    {
        var viewer = await ViewerAsync();
        var ordered = await OrderedAsync(12);
        var answer = await ExploreAsync(viewer, ordered.AsEnumerable().Reverse(), open: true);
        Assert.Equal(ordered.Take(OutingLimits.RailMax), answer.Items.Select(i => i.UserId));
        Assert.Equal(0, answer.LockedCount);
    }

    [IntegrationFact]
    public async Task The_viewer_hidden_people_blocks_friends_and_waiting_requests_are_left_out()
    {
        var viewer = await ViewerAsync();
        var pool = new List<Guid> { viewer };
        List<Guid> good;
        await using (var ctx = CreateContext())
        {
            good = await PeopleKit.PeopleAsync(ctx, 3);
            pool.AddRange(good);
            foreach (var (_, seed) in PeopleKit.Hidden) pool.Add(await seed(ctx, _ => { }));
            var blocked = await PeopleKit.PersonAsync(ctx);
            var friend = await PeopleKit.PersonAsync(ctx);
            var iAsked = await PeopleKit.PersonAsync(ctx);
            var askedMe = await PeopleKit.PersonAsync(ctx);
            await FeedKit.BlockAsync(ctx, blocked, viewer);
            await FriendSeed.FriendsAsync(ctx, viewer, [friend]);
            await FriendSeed.RequestsAsync(ctx, viewer, [iAsked]);
            await FriendSeed.RequestsAsync(ctx, askedMe, [viewer]);
            pool.AddRange([blocked, friend, iAsked, askedMe]);
        }
        var answer = await ExploreAsync(viewer, pool, open: false);
        Assert.Equal(good.Order(), answer.Items.Select(i => i.UserId).Order());
        Assert.Equal(0, answer.LockedCount);
    }
}
