using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Paging;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Integration.People;

// People Near You on a real database: same district inside 7 days under the discoverable rule; switch off = a capped count
// and no person statement; the grid pages by keyset to the last person. Needs RENTNEARBY_TEST_DB.
public class PeopleNearIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid Viewer, Guid District)> SceneAsync()
    {
        var district = Guid.NewGuid();
        await using var ctx = CreateContext();
        return (await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district)), district);
    }

    private async Task<List<Guid>> BlockIdsAsync(Guid viewer, Guid district)
    {
        await using var ctx = CreateContext();
        var block = await PeopleKit.Reader(Db, ctx).NearBlockAsync(PeopleKit.Viewer(viewer), district);
        Assert.Equal(NearPeopleStates.Open, block.State);
        Assert.Equal(0, block.LockedCount);
        return block.Items.Select(i => i.UserId).ToList();
    }

    [IntegrationFact]
    public async Task Fresh_people_of_the_district_are_listed_most_recently_active_first_without_the_viewer()
    {
        var (viewer, district) = await SceneAsync();
        Guid today, week, never;
        await using (var ctx = CreateContext())
        {
            week = await PeopleKit.PersonAsync(ctx, profile: p => { PeopleKit.InDistrict(district)(p); p.LastActiveDate = PeopleKit.Today.AddDays(-3); });
            never = await PeopleKit.PersonAsync(ctx, profile: p => { PeopleKit.InDistrict(district)(p); p.LastActiveDate = null; });
            today = await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district));
        }
        Assert.Equal([today, week, never], await BlockIdsAsync(viewer, district));
    }

    [IntegrationFact]
    public async Task The_same_activity_day_orders_by_the_newest_area_report()
    {
        var (viewer, district) = await SceneAsync();
        Guid older, newer;
        await using (var ctx = CreateContext())
        {
            older = await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district, TimeSpan.FromDays(2)));
            newer = await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district, TimeSpan.FromMinutes(5)));
        }
        Assert.Equal([newer, older], await BlockIdsAsync(viewer, district));
    }

    [IntegrationFact]
    public async Task An_area_older_than_seven_days_and_another_district_are_not_near()
    {
        var (viewer, district) = await SceneAsync();
        Guid inside;
        await using (var ctx = CreateContext())
        {
            await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district, TimeSpan.FromDays(7) + TimeSpan.FromMinutes(5)));
            await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(Guid.NewGuid()));
            await PeopleKit.PersonAsync(ctx);
            inside = await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(5)));
        }
        Assert.Equal([inside], await BlockIdsAsync(viewer, district));
    }

    [IntegrationFact]
    public async Task A_person_who_is_not_discoverable_is_never_near()
    {
        var (viewer, district) = await SceneAsync();
        Guid shown;
        await using (var ctx = CreateContext())
        {
            foreach (var (_, seed) in PeopleKit.Hidden) await seed(ctx, PeopleKit.InDistrict(district));
            var iBlocked = await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district));
            var blockedMe = await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district));
            await FeedKit.BlockAsync(ctx, viewer, iBlocked);
            await FeedKit.BlockAsync(ctx, blockedMe, viewer);
            shown = await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district));
        }
        Assert.Equal([shown], await BlockIdsAsync(viewer, district));

        await using var page = CreateContext();
        var grid = await PeopleKit.Reader(Db, page).NearPageAsync(PeopleKit.Viewer(viewer), district, null, 30);
        Assert.Equal([shown], grid.Value!.Items.Select(i => i.UserId).ToArray());
    }

    [IntegrationFact]
    public async Task The_block_shows_ten_and_says_there_are_more()
    {
        var (viewer, district) = await SceneAsync();
        await using (var ctx = CreateContext())
            await PeopleKit.PeopleAsync(ctx, 11, PeopleKit.InDistrict(district));
        await using var read = CreateContext();
        var block = await PeopleKit.Reader(Db, read).NearBlockAsync(PeopleKit.Viewer(viewer), district);
        Assert.Equal(OutingLimits.RailMax, block.Items.Count);
        Assert.True(block.More);
        Assert.All(block.Items, i => Assert.Null(i.Username));
    }

    [IntegrationFact]
    public async Task Ten_people_are_not_more()
    {
        var (viewer, district) = await SceneAsync();
        await using (var ctx = CreateContext())
            await PeopleKit.PeopleAsync(ctx, 10, PeopleKit.InDistrict(district));
        await using var read = CreateContext();
        var block = await PeopleKit.Reader(Db, read).NearBlockAsync(PeopleKit.Viewer(viewer), district);
        Assert.Equal(10, block.Items.Count);
        Assert.False(block.More);
    }

    [IntegrationFact]
    public async Task Switch_off_is_one_capped_count_with_no_person_and_never_builds_the_list()
    {
        var (viewer, district) = await SceneAsync();
        await using (var ctx = CreateContext())
            await PeopleKit.PeopleAsync(ctx, 5, PeopleKit.InDistrict(district));

        var poolCounter = new QueryCounter();
        ApplicationDbContext PoolContext() => new(QueryCounterExtensions.CountingOptions(Db.ConnectionString!, poolCounter));
        var ranked = PeopleKit.Ranked(Db, PoolContext);

        await using (var cold = Db.CreateCountingContext(out var coldCounter))
        {
            var block = await PeopleKit.Reader(Db, cold, ranked: ranked).NearBlockAsync(PeopleKit.Viewer(viewer, nearMe: false), district);
            Assert.Equal(NearPeopleStates.Locked, block.State);
            Assert.Empty(block.Items);
            Assert.False(block.More);
            Assert.Equal(OutingLimits.PeopleNearLockedMax, block.LockedCount);
            Assert.Equal(1, coldCounter.Count);
            Assert.Equal(0, poolCounter.Count);
            Assert.Contains("LIMIT", coldCounter.Commands[0]);
            Assert.DoesNotContain("\"Name\"", coldCounter.Commands[0].Replace("u.\"Name\", '')) <> ''", string.Empty));
            Assert.DoesNotContain("ProfilePhotoUrl", coldCounter.Commands[0]);

            var json = JsonSerializer.Serialize(block, OutingModel.Wire);
            Assert.DoesNotContain("userId", json);
            Assert.DoesNotContain("name", json);
            Assert.DoesNotContain("photo", json, StringComparison.OrdinalIgnoreCase);
        }

        // Once an open viewer has built the district list, the locked count comes from it.
        await using (var open = CreateContext())
            await PeopleKit.Reader(Db, open, ranked: ranked).NearBlockAsync(PeopleKit.Viewer(viewer), district);
        poolCounter.Reset();
        await using var warm = Db.CreateCountingContext(out var warmCounter);
        var again = await PeopleKit.Reader(Db, warm, ranked: ranked).NearBlockAsync(PeopleKit.Viewer(viewer, nearMe: false), district);
        Assert.Equal(3, again.LockedCount);
        Assert.Equal(0, warmCounter.Count);
        Assert.Equal(0, poolCounter.Count);
    }

    [IntegrationFact]
    public async Task The_locked_count_never_counts_the_viewer_and_is_zero_when_nobody_is_near()
    {
        var (viewer, district) = await SceneAsync();
        await using (var alone = CreateContext())
            Assert.Equal(0, (await PeopleKit.Reader(Db, alone).NearBlockAsync(PeopleKit.Viewer(viewer, nearMe: false), district)).LockedCount);

        await using (var ctx = CreateContext())
            await PeopleKit.PeopleAsync(ctx, 2, PeopleKit.InDistrict(district));
        await using var read = CreateContext();
        Assert.Equal(2, (await PeopleKit.Reader(Db, read).NearBlockAsync(PeopleKit.Viewer(viewer, nearMe: false), district)).LockedCount);
    }

    [IntegrationFact]
    public async Task The_locked_count_holds_no_private_held_or_under_age_person()
    {
        var (viewer, district) = await SceneAsync();
        await using (var ctx = CreateContext())
            foreach (var (_, seed) in PeopleKit.Hidden) await seed(ctx, PeopleKit.InDistrict(district));
        await using var read = CreateContext();
        Assert.Equal(0, (await PeopleKit.Reader(Db, read).NearBlockAsync(PeopleKit.Viewer(viewer, nearMe: false), district)).LockedCount);
    }

    [IntegrationFact]
    public async Task An_open_block_is_one_statement_warm_and_an_empty_district_is_none()
    {
        var (viewer, district) = await SceneAsync();
        await using (var ctx = CreateContext())
            await PeopleKit.PeopleAsync(ctx, 6, PeopleKit.InDistrict(district));
        var ranked = PeopleKit.Ranked(Db);
        await using (var first = CreateContext())
            await PeopleKit.Reader(Db, first, ranked: ranked).NearBlockAsync(PeopleKit.Viewer(viewer), district);
        await using (var warm = Db.CreateCountingContext(out var counter))
        {
            var block = await PeopleKit.Reader(Db, warm, ranked: ranked).NearBlockAsync(PeopleKit.Viewer(viewer), district);
            Assert.Equal(6, block.Items.Count);
            Assert.Equal(1, counter.Count);
        }

        var empty = Guid.NewGuid();
        await using var none = Db.CreateCountingContext(out var noneCounter);
        var nobody = await PeopleKit.Reader(Db, none).NearBlockAsync(PeopleKit.Viewer(viewer), empty);
        Assert.Empty(nobody.Items);
        Assert.Equal(NearPeopleStates.Open, nobody.State);
        Assert.Equal(0, noneCounter.Count);
    }

    [IntegrationFact]
    public async Task A_person_who_went_private_or_blocked_the_viewer_after_the_list_was_cached_is_dropped()
    {
        var (viewer, district) = await SceneAsync();
        List<Guid> people;
        await using (var ctx = CreateContext())
            people = await PeopleKit.PeopleAsync(ctx, 4, PeopleKit.InDistrict(district));
        var ranked = PeopleKit.Ranked(Db);
        await using (var first = CreateContext())
            Assert.Equal(4, (await PeopleKit.Reader(Db, first, ranked: ranked).NearBlockAsync(PeopleKit.Viewer(viewer), district)).Items.Count);
        await using (var ctx = CreateContext())
        {
            await FeedKit.BlockAsync(ctx, people[0], viewer);
            await ctx.Set<UserProfile>().Where(p => p.UserId == people[1]).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsPrivate, true));
            await ctx.Set<UserProfile>().Where(p => p.UserId == people[2]).ExecuteUpdateAsync(s => s.SetProperty(p => p.LastDistrictId, Guid.NewGuid()));
        }
        await using var read = CreateContext();
        var block = await PeopleKit.Reader(Db, read, ranked: ranked).NearBlockAsync(PeopleKit.Viewer(viewer), district);
        Assert.Equal([people[3]], block.Items.Select(i => i.UserId).ToArray());
    }

    // Walks the whole grid; every page is one statement on the request.
    private async Task<(List<Guid> Ids, int Pages)> WalkAsync(Guid viewer, Guid district, int limit)
    {
        var ranked = PeopleKit.Ranked(Db);
        var seen = new List<Guid>();
        string? cursor = null;
        var pages = 0;
        do
        {
            await using var ctx = Db.CreateCountingContext(out var counter);
            var outcome = await PeopleKit.Reader(Db, ctx, ranked: ranked).NearPageAsync(PeopleKit.Viewer(viewer), district, cursor, limit);
            Assert.True(outcome.Ok, outcome.ErrorType);
            Assert.Equal(1, counter.Count);
            Assert.InRange(outcome.Value!.Items.Count, 1, 20);
            seen.AddRange(outcome.Value.Items.Select(i => i.UserId));
            cursor = outcome.Value.NextCursor;
            pages++;
        } while (cursor is not null && pages < 50);
        return (seen, pages);
    }

    [IntegrationFact]
    public async Task The_grid_pages_by_keyset_without_a_repeat_to_the_last_person()
    {
        var (viewer, district) = await SceneAsync();
        await using (var ctx = CreateContext())
            for (var i = 0; i < 45; i++)
                await PeopleKit.PersonAsync(ctx, profile: p =>
                {
                    PeopleKit.InDistrict(district, TimeSpan.FromMinutes(10 + i))(p);
                    p.LastActiveDate = i % 3 == 0 ? null : PeopleKit.Today.AddDays(-(i % 2));
                });

        var small = await WalkAsync(viewer, district, 2);
        Assert.Equal(23, small.Pages);
        Assert.Equal(45, small.Ids.Distinct().Count());
        var full = await WalkAsync(viewer, district, 20);
        Assert.Equal(3, full.Pages);
        Assert.Equal(45, full.Ids.Distinct().Count());
        Assert.Equal(45, full.Ids.Count);
        Assert.Equal(full.Ids, small.Ids);

        // A client limit above the page size is clamped.
        await using var whole = CreateContext();
        var clamped = await PeopleKit.Reader(Db, whole).NearPageAsync(PeopleKit.Viewer(viewer), district, null, 30);
        Assert.Equal(full.Ids.Take(20), clamped.Value!.Items.Select(i => i.UserId));
        Assert.NotNull(clamped.Value.NextCursor);
    }

    private static string Altered(string cursor) => cursor[..3] + (cursor[3] == 'A' ? 'B' : 'A') + cursor[4..];

    // Six people of one activity day, newest area report first; pages of two.
    private async Task<(Guid Viewer, Guid District, List<Guid> People)> SixAsync(DateOnly? day)
    {
        var (viewer, district) = await SceneAsync();
        var people = new List<Guid>();
        await using var ctx = CreateContext();
        for (var i = 0; i < 6; i++)
            people.Add(await PeopleKit.PersonAsync(ctx, profile: p =>
            {
                PeopleKit.InDistrict(district, TimeSpan.FromMinutes(10 + i))(p);
                p.LastActiveDate = day;
            }));
        return (viewer, district, people);
    }

    // Without a shared cache every page rebuilds the ranked list.
    private async Task<(List<Guid> Ids, string? Next)> PageAsync(Guid viewer, Guid district, string? cursor, RankedListCache? ranked = null)
    {
        await using var ctx = Db.CreateCountingContext(out var counter);
        var outcome = await PeopleKit.Reader(Db, ctx, ranked: ranked).NearPageAsync(PeopleKit.Viewer(viewer), district, cursor, 2);
        Assert.True(outcome.Ok, outcome.ErrorType);
        Assert.InRange(counter.Count, 0, 1);
        return (outcome.Value!.Items.Select(i => i.UserId).ToList(), outcome.Value.NextCursor);
    }

    // X1-33 scenario 1: the last person of page 1 opens the app (sorts first now); page 2 still starts where page 1 ended.
    [IntegrationFact]
    public async Task The_last_person_of_a_page_moving_to_the_top_does_not_repeat_or_shorten_the_grid()
    {
        var (viewer, district, people) = await SixAsync(PeopleKit.Today.AddDays(-1));
        var first = await PageAsync(viewer, district, null);
        Assert.Equal(people.Take(2), first.Ids);

        await using (var ctx = CreateContext())
            await ctx.Set<UserProfile>().Where(p => p.UserId == people[1]).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.LastActiveDate, PeopleKit.Today).SetProperty(p => p.LastDistrictAt, DateTime.UtcNow));

        var second = await PageAsync(viewer, district, first.Next);
        Assert.Equal(people.Skip(2).Take(2), second.Ids);
        var third = await PageAsync(viewer, district, second.Next);
        Assert.Equal(people.Skip(4), third.Ids);
        Assert.Null(third.Next);

        var top = await PageAsync(viewer, district, null);
        Assert.Equal(people[1], top.Ids[0]);
    }

    // X1-33 scenario 2: the last person of page 1 leaves (no profile row, inactive) while the cached list still names him.
    [IntegrationFact]
    public async Task The_last_person_of_a_page_deleting_the_account_does_not_end_the_grid()
    {
        var (viewer, district, people) = await SixAsync(PeopleKit.Today.AddDays(-1));
        var ranked = PeopleKit.Ranked(Db);
        var first = await PageAsync(viewer, district, null, ranked);
        Assert.Equal(people.Take(2), first.Ids);

        await using (var ctx = CreateContext())
        {
            await ctx.Set<UserProfile>().Where(p => p.UserId == people[1]).ExecuteDeleteAsync();
            await ctx.Users.Where(u => u.Id == people[1]).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        }

        var second = await PageAsync(viewer, district, first.Next, ranked);
        Assert.Equal(people.Skip(2).Take(2), second.Ids);
        Assert.NotNull(second.Next);
        var fresh = await PageAsync(viewer, district, first.Next);
        Assert.Equal(second.Ids, fresh.Ids);
        var third = await PageAsync(viewer, district, second.Next, ranked);
        Assert.Equal(people.Skip(4), third.Ids);
    }

    // The anchor of a person who was never active (no activity day) round-trips through the cursor.
    [IntegrationFact]
    public async Task A_page_that_ends_on_a_never_active_person_continues_with_the_next_never_active_people()
    {
        var (viewer, district, people) = await SixAsync(null);
        var first = await PageAsync(viewer, district, null);
        var second = await PageAsync(viewer, district, first.Next);
        var third = await PageAsync(viewer, district, second.Next);
        Assert.Equal(people, first.Ids.Concat(second.Ids).Concat(third.Ids));
        Assert.Null(third.Next);
    }

    [IntegrationFact]
    public async Task A_cursor_that_is_forged_or_of_another_list_is_refused()
    {
        var (viewer, district) = await SceneAsync();
        await using var ctx = Db.CreateCountingContext(out var counter);
        var reader = PeopleKit.Reader(Db, ctx);
        var (at, id) = (DateTime.UtcNow, Guid.NewGuid());
        var good = KeysetCursor.SignList(PeopleReader.NearScope(district), 700_000, at.Ticks, id, 2);
        foreach (var cursor in new[]
                 {
                     "not-a-cursor", KeysetCursor.Encode(at, id), KeysetCursor.Sign(at, id, 2),
                     KeysetCursor.Sign(at, id, 2) + "." + KeysetCursor.Sign(at.Date, id, 2),
                     KeysetCursor.SignList(PeopleReader.NearScope(Guid.NewGuid()), 700_000, at.Ticks, id, 2),
                     KeysetCursor.SignList("explore", 700_000, 0, id, 2), Altered(good), good + "A",
                 })
        {
            var outcome = await reader.NearPageAsync(PeopleKit.Viewer(viewer), district, cursor, 20);
            Assert.Equal(SocialErrorTypes.InvalidPlan, outcome.ErrorType);
            Assert.Contains("cursor", JsonSerializer.Serialize(outcome.ErrorData));
        }
        Assert.Equal(0, counter.Count);
    }

    [IntegrationFact]
    public async Task The_grid_with_the_switch_off_is_plus_required_near_me_before_any_statement()
    {
        var (viewer, district) = await SceneAsync();
        await using var ctx = Db.CreateCountingContext(out var counter);
        var outcome = await PeopleKit.Reader(Db, ctx).NearPageAsync(PeopleKit.Viewer(viewer, nearMe: false), district, null, 20);
        Assert.Equal(SocialErrorTypes.PlusRequired, outcome.ErrorType);
        Assert.Contains(PlusFeatures.NearMe, JsonSerializer.Serialize(outcome.ErrorData));
        Assert.Null(outcome.Value);
        Assert.Equal(0, counter.Count);
    }

    [IntegrationFact]
    public async Task A_card_carries_the_portrait_thumb_and_no_district_or_time()
    {
        var (viewer, district) = await SceneAsync();
        await using (var ctx = CreateContext())
            await PeopleKit.PersonAsync(ctx, profile: PeopleKit.InDistrict(district),
                user: u => u.ProfilePhotoUrl = "https://res.cloudinary.com/demo/image/upload/v1/people/a.jpg");
        await using var read = CreateContext();
        var block = await PeopleKit.Reader(Db, read).NearBlockAsync(PeopleKit.Viewer(viewer), district);
        var card = Assert.Single(block.Items);
        Assert.Contains("c_fill,g_face,w_360,h_504", card.CardPhotoUrl);
        var json = JsonSerializer.Serialize(block, OutingModel.Wire);
        Assert.DoesNotContain("district", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(district.ToString(), json);
        Assert.DoesNotContain("username", json);
    }
}
