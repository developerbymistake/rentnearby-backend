using System.Text.Json;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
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

    // Friends Explore of an open viewer is a list of everybody, and the test database is shared: these people are active on
    // days far in the past and the walk starts from a cursor just above them.
    private static DateOnly OwnDays() => DateOnly.FromDayNumber(Random.Shared.Next(100_000, 600_000));

    private async Task<ExploreOutcome<FriendExploreDto>> PageAsync(Guid viewer, string? cursor, bool open = true)
    {
        await using var ctx = CreateContext();
        return await PeopleKit.Reader(Db, ctx, PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, [])))
            .ExplorePageAsync(PeopleKit.Viewer(viewer, peopleSearch: open), cursor);
    }

    [IntegrationFact]
    public async Task An_open_viewer_pages_through_everybody_latest_active_first_without_a_repeat()
    {
        var viewer = await ViewerAsync();
        var day = OwnDays();
        var seeded = new List<(Guid Id, DateOnly Day)>();
        var leftOut = new List<Guid>();
        await using (var ctx = CreateContext())
        {
            // Three or more people of one day, so a page edge falls inside a day.
            for (var i = 0; i < 45; i++)
            {
                var active = day.AddDays(-(i / 7));
                seeded.Add((await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = active), active));
            }
            foreach (var (label, seed) in PeopleKit.Hidden)
                if (label != "no profile") leftOut.Add(await seed(ctx, p => p.LastActiveDate = day));
            var friend = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = day);
            await FriendSeed.FriendsAsync(ctx, viewer, [friend]);
            leftOut.Add(friend);
        }
        var expected = seeded.OrderByDescending(s => s.Day).ThenBy(s => s.Id, Comparer<Guid>.Create(TripExpenseEngine.CompareIds))
            .Select(s => s.Id).ToList();

        var seen = new List<Guid>();
        string? cursor = KeysetCursor.SignList("explore", day.DayNumber + 1, 0, Guid.Empty, 2);
        for (var page = 0; cursor is not null && page < 20 && seen.Count(expected.Contains) < expected.Count; page++)
        {
            var outcome = await PageAsync(viewer, cursor);
            Assert.True(outcome.Ok, outcome.ErrorType);
            Assert.Equal(0, outcome.Value!.LockedCount);
            Assert.InRange(outcome.Value.Items.Count, 1, 20);
            seen.AddRange(outcome.Value.Items.Select(i => i.UserId));
            cursor = outcome.Value.NextCursor;
        }
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(expected, seen.Where(expected.Contains).ToList());
        Assert.Empty(seen.Intersect(leftOut));

        var first = await PageAsync(viewer, null);
        Assert.Equal(20, first.Value!.Items.Count);
        Assert.NotNull(first.Value.NextCursor);
    }

    [IntegrationFact]
    public async Task A_free_viewer_gets_no_cursor_and_a_sent_cursor_is_refused()
    {
        var viewer = await ViewerAsync();
        var ordered = await OrderedAsync(8);
        var answer = await ExploreAsync(viewer, ordered, open: false);
        Assert.Null(answer.NextCursor);

        var refused = await PageAsync(viewer, KeysetCursor.SignList("explore", 1, 0, Guid.NewGuid(), 2), open: false);
        Assert.Equal(SocialErrorTypes.PlusRequired, refused.ErrorType);
        Assert.Null(refused.Value);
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
