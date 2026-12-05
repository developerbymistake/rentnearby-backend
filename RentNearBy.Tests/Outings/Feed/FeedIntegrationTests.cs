using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

public class FeedIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid Viewer, Guid Owner)> PeopleAsync(
        long? viewerEventCity = null, string viewerGender = SocialGenders.Male, Guid? viewerDistrict = null)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, 2);
        await SocialSeed.ProfileAsync(ctx, ids[0], viewerGender, eventCityKey: viewerEventCity, ownDistrictId: viewerDistrict);
        await SocialSeed.ProfileAsync(ctx, ids[1], SocialGenders.Female);
        return (ids[0], ids[1]);
    }

    private async Task<List<Guid>> FeedIdsAsync(Guid viewer, FeedQuery query, bool plus = false, FeedKit.Districts? districts = null)
    {
        await using var ctx = CreateContext();
        var outcome = await FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4, plus), districts: districts).FeedAsync(viewer, query);
        Assert.True(outcome.Ok, outcome.ErrorType);
        return outcome.Page!.Items.Select(i => i.TripId).ToList();
    }

    [IntegrationFact]
    public async Task Public_live_outing_of_another_person_is_in_the_feed()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var trip = await FeedKit.PlanAsync(ctx, owner, city);
        Assert.Equal(new[] { trip }, await FeedIdsAsync(viewer, FeedKit.Plans(city)));
    }

    [IntegrationFact]
    public async Task My_own_outing_is_in_my_feed_as_an_owner_card()
    {
        var city = FeedKit.NewCity();
        var (viewer, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var trip = await FeedKit.PlanAsync(ctx, viewer, city);
        var card = Assert.Single((await FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4)).FeedAsync(viewer, FeedKit.Plans(city))).Page!.Items);
        Assert.Equal((trip, OutingMyStates.Owner, (bool?)null), (card.TripId, card.MyState, card.ReadOnly));
    }

    [IntegrationFact]
    public async Task No_outing_when_a_block_exists_either_way_with_the_owner()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        await FeedKit.PlanAsync(ctx, owner, city);
        await FeedKit.BlockAsync(ctx, owner, viewer);
        Assert.Empty(await FeedIdsAsync(viewer, FeedKit.Plans(city)));
    }

    [IntegrationFact]
    public async Task No_outing_when_a_block_exists_with_any_joined_member()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var member = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var trip = await FeedKit.PlanAsync(ctx, owner, city);
        await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        await FeedKit.BlockAsync(ctx, viewer, member);
        Assert.Empty(await FeedIdsAsync(viewer, FeedKit.Plans(city)));
    }

    [IntegrationFact]
    public async Task No_private_outing()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        await FeedKit.PlanAsync(ctx, owner, city, OutingVisibilities.InviteOnly);
        Assert.Empty(await FeedIdsAsync(viewer, FeedKit.Plans(city)));
    }

    [IntegrationFact]
    public async Task A_friends_outing_is_in_the_feed_of_a_friend_only()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        var (stranger, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, owner, [viewer]);
        var trip = await FeedKit.PlanAsync(ctx, owner, city, OutingVisibilities.Friends);
        Assert.Equal(new[] { trip }, await FeedIdsAsync(viewer, FeedKit.Plans(city)));
        Assert.Empty(await FeedIdsAsync(stranger, FeedKit.Plans(city)));
    }

    [IntegrationFact]
    public async Task No_locked_hidden_ended_or_deleted_outing()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        await FeedKit.PlanAsync(ctx, owner, city, change: t => t.LockedAt = now);
        await FeedKit.PlanAsync(ctx, owner, city, change: t => t.HiddenByAdminAt = now);
        await FeedKit.PlanAsync(ctx, owner, city, change: t => { t.State = OutingStates.Completed; t.CompletedAt = now; });
        await FeedKit.PlanAsync(ctx, owner, city, change: t =>
        {
            t.StartDate = IstTime.TodayIst(now).AddDays(-3);
            t.EndDate = IstTime.TodayIst(now).AddDays(-2);
            t.EndsAt = now.AddMinutes(-1);
        });
        Assert.Empty(await FeedIdsAsync(viewer, FeedKit.Plans(city)));
    }

    [IntegrationFact]
    public async Task Who_filter_returns_only_that_join_rule_and_a_man_sees_women_only_as_not_open()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var anyone = await FeedKit.PlanAsync(ctx, owner, city);
        var women = await FeedKit.PlanAsync(ctx, owner, city, joinGender: JoinGenders.Women);
        Assert.Equal(new[] { women }, await FeedIdsAsync(viewer, FeedKit.Plans(city, JoinGenders.Women)));
        Assert.Equal(new[] { anyone }, await FeedIdsAsync(viewer, FeedKit.Plans(city, JoinGenders.Anyone)));

        await using var read = CreateContext();
        var page = (await FeedKit.Reader(Db, read).FeedAsync(viewer, FeedKit.Plans(city))).Page!;
        Assert.Equal(OutingMyStates.NotOpen, page.Items.Single(i => i.TripId == women).MyState);
        Assert.Equal(OutingMyStates.None, page.Items.Single(i => i.TripId == anyone).MyState);
    }

    [IntegrationFact]
    public async Task Newest_first_and_the_signed_cursor_continues_without_repeats()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
            ids.Add(await FeedKit.PlanAsync(ctx, owner, city, change: t => t.CreatedAt = DateTime.UtcNow.AddMinutes(-10 + i)));
        await using var read = CreateContext();
        var reader = FeedKit.Reader(Db, read);
        var first = (await reader.FeedAsync(viewer, FeedKit.Plans(city) with { Limit = 3 })).Page!;
        Assert.Equal(ids.AsEnumerable().Reverse().Take(3), first.Items.Select(i => i.TripId));
        Assert.True(KeysetCursor.TryRead(first.NextCursor, out var at, out var id, out var depth));
        Assert.Equal(2, depth);
        var second = (await reader.FeedAsync(viewer, FeedKit.Plans(city) with
        {
            Limit = 3, Cursor = new FeedCursor(at, id, depth), CursorText = first.NextCursor,
        })).Page!;
        Assert.Equal(ids.Take(2).Reverse(), second.Items.Select(i => i.TripId));
        Assert.Null(second.NextCursor);
    }

    [IntegrationFact]
    public async Task Events_need_a_stored_event_city()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync(viewerEventCity: null);
        await using var ctx = CreateContext();
        await FeedKit.EventAsync(ctx, owner, city);
        var outcome = await FeedKit.Reader(Db, ctx).FeedAsync(viewer, FeedKit.Events(city));
        Assert.Equal(SocialErrorTypes.LocationRequired, outcome.ErrorType);
    }

    [IntegrationFact]
    public async Task Events_of_my_event_city_are_free()
    {
        var city = FeedKit.NewCity();
        await using var ctx = CreateContext();
        var district = await FeedKit.DistrictRowAsync(ctx);
        var (viewer, owner) = await PeopleAsync(viewerEventCity: city, viewerDistrict: district.Id);
        var ev = await FeedKit.EventAsync(ctx, owner, city, t => t.DistrictId = district.Id);
        var districts = new FeedKit.Districts().With(city, district);
        Assert.Equal(new[] { ev }, await FeedIdsAsync(viewer, FeedKit.Events(city), districts: districts));
    }

    [IntegrationFact]
    public async Task Events_of_another_city_need_travel_mode()
    {
        var home = FeedKit.NewCity();
        var away = FeedKit.NewCity();
        await using var ctx = CreateContext();
        var mine = await FeedKit.DistrictRowAsync(ctx);
        var theirs = await FeedKit.DistrictRowAsync(ctx);
        var (viewer, owner) = await PeopleAsync(viewerEventCity: home, viewerDistrict: mine.Id);
        var ev = await FeedKit.EventAsync(ctx, owner, away, t => t.DistrictId = theirs.Id);
        var districts = new FeedKit.Districts().With(home, mine).With(away, theirs);
        var refused = await FeedKit.Reader(Db, ctx, districts: districts).FeedAsync(viewer, FeedKit.Events(away));
        Assert.Equal(SocialErrorTypes.PlusRequired, refused.ErrorType);
        Assert.Contains(PlusFeatures.TravelMode, System.Text.Json.JsonSerializer.Serialize(refused.ErrorData));
        Assert.Equal(new[] { ev }, await FeedIdsAsync(viewer, FeedKit.Events(away), plus: true, districts: districts));
    }

    [IntegrationFact]
    public async Task Near_me_needs_plus_and_merges_the_city_keys()
    {
        var centre = FeedKit.NewCity();
        var close = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var a = await FeedKit.PlanAsync(ctx, owner, centre, change: t => t.CreatedAt = DateTime.UtcNow.AddMinutes(-2));
        var b = await FeedKit.PlanAsync(ctx, owner, close, change: t => t.CreatedAt = DateTime.UtcNow.AddMinutes(-1));
        var catalog = new FeedKit.Catalog(
            new TripCityInfo { CityKey = centre, Latitude = 29.38, Longitude = 79.45 },
            new TripCityInfo { CityKey = close, Latitude = 29.6, Longitude = 79.66 });
        var near = FeedKit.Plans(centre) with { Near = true };
        var free = await FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4), catalog: catalog).FeedAsync(viewer, near);
        Assert.Equal(SocialErrorTypes.PlusRequired, free.ErrorType);
        var plus = await FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(10, plus: true), catalog: catalog).FeedAsync(viewer, near);
        Assert.Equal(new[] { b, a }, plus.Page!.Items.Select(i => i.TripId));
    }

    [IntegrationFact]
    public async Task A_stale_cached_page_drops_an_outing_that_went_away()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var gone = await FeedKit.PlanAsync(ctx, owner, city);
        var stays = await FeedKit.PlanAsync(ctx, owner, city);
        var store = new FeedCacheTests.MemoryStore();
        await using (var warm = CreateContext())
            Assert.Equal(2, (await FeedKit.Reader(Db, warm, store: store).FeedAsync(viewer, FeedKit.Plans(city))).Page!.Items.Count);
        await ctx.Trips.Where(t => t.Id == gone).ExecuteUpdateAsync(s => s.SetProperty(t => t.HiddenByAdminAt, DateTime.UtcNow));
        await using var read = CreateContext();
        var page = (await FeedKit.Reader(Db, read, store: store).FeedAsync(viewer, FeedKit.Plans(city))).Page!;
        Assert.Equal(new[] { stays }, page.Items.Select(i => i.TripId));
    }

    [IntegrationFact]
    public async Task A_member_sees_member_and_a_requester_sees_requested()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var joined = await FeedKit.PlanAsync(ctx, owner, city);
        var asked = await FeedKit.PlanAsync(ctx, owner, city);
        await BuddySeed.MembersAsync(ctx, joined, owner, [viewer]);
        await RentNearBy.Tests.Support.Outings.OutingSeed.JoinRequestAsync(ctx, asked, owner, viewer);
        await using var read = CreateContext();
        var items = (await FeedKit.Reader(Db, read).FeedAsync(viewer, FeedKit.Plans(city))).Page!.Items;
        Assert.Equal(OutingMyStates.Member, items.Single(i => i.TripId == joined).MyState);
        Assert.Equal(2, items.Single(i => i.TripId == joined).GoingCount);
        Assert.Equal(5, items.Single(i => i.TripId == joined).SeatsLeft);
        Assert.Equal(OutingMyStates.Requested, items.Single(i => i.TripId == asked).MyState);
    }
}
