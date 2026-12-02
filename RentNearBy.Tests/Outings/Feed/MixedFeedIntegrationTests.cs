using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

// The new feed shapes on a real database (EXPLORE_ARCH 4.2, Z3, Z5): event scope none / city / all on every mixed shape, the
// date window of a city search, the order by FeedAt, popular by members, friends and invite-only outings never in a new shape,
// the district gate from the SERVER-written own district (never LastDistrictId), the cursor round trip on FeedAt. City lists use a city
// key of their own; the all-cities shapes seed rows that sort first. Needs RENTNEARBY_TEST_DB.
public class MixedFeedIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static DateOnly Today => IstTime.TodayIst(DateTime.UtcNow);

    private async Task<(Guid Viewer, Guid Owner)> PeopleAsync(long? viewerEventCity = null, Guid? viewerDistrict = null)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, 2);
        await SocialSeed.ProfileAsync(ctx, ids[0], SocialGenders.Male, eventCityKey: viewerEventCity, ownDistrictId: viewerDistrict);
        await SocialSeed.ProfileAsync(ctx, ids[1], SocialGenders.Female);
        return (ids[0], ids[1]);
    }

    private async Task<FeedOutcome> FeedAsync(Guid viewer, FeedQuery query, bool plus = false, FeedKit.Districts? districts = null)
    {
        await using var ctx = CreateContext();
        return await FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4, plus), districts: districts).FeedAsync(viewer, query);
    }

    private async Task<List<Guid>> IdsAsync(Guid viewer, FeedQuery query, bool plus = false)
    {
        var outcome = await FeedAsync(viewer, query, plus);
        Assert.True(outcome.Ok, outcome.ErrorType);
        return outcome.Page!.Items.Select(i => i.TripId).ToList();
    }

    private static void Exact(Trip t, DateOnly start, DateOnly end)
    {
        t.StartDate = start;
        t.EndDate = end;
        t.EndsAt = OutingClock.EndsAtExact(end);
    }

    private static void Rough(Trip t, DateOnly until)
    {
        t.WindowUntil = until;
        t.EndsAt = OutingClock.EndsAtRough(until);
    }

    private static void At(Trip t, DateTime atUtc)
    {
        var day = OutingClock.EventDate(atUtc);
        t.EventAt = atUtc;
        t.StartDate = day;
        t.EndDate = day;
        t.EndsAt = OutingClock.EndsAtEvent(atUtc);
    }

    private static async Task<Guid> DistrictAsync(ApplicationDbContext ctx, bool active = true)
    {
        var d = new District { Id = Guid.NewGuid(), Name = "Test district", StateName = "Uttarakhand", IsActive = active, CreatedAt = DateTime.UtcNow };
        ctx.Set<District>().Add(d);
        await ctx.SaveChangesAsync();
        return d.Id;
    }

    // ---------------------------------------------------------------- event scope

    [IntegrationFact]
    public async Task A_city_list_has_events_only_for_the_own_event_city_or_travel_mode()
    {
        var city = FeedKit.NewCity();
        var other = FeedKit.NewCity();
        var (own, owner) = await PeopleAsync(viewerEventCity: city);
        var (elsewhere, _) = await PeopleAsync(viewerEventCity: other);
        var (nowhere, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var plan = await FeedKit.PlanAsync(ctx, owner, city);
        var ev = await FeedKit.EventAsync(ctx, owner, city);

        Assert.Equal(new[] { ev, plan }.Order(), (await IdsAsync(own, FeedKit.All(city))).Order());
        Assert.Equal(new[] { plan }, await IdsAsync(elsewhere, FeedKit.All(city)));
        Assert.Equal(new[] { plan }, await IdsAsync(nowhere, FeedKit.All(city)));
        Assert.Equal(new[] { ev, plan }.Order(), (await IdsAsync(nowhere, FeedKit.All(city), plus: true)).Order());
    }

    [IntegrationFact]
    public async Task A_mixed_list_never_refuses_a_viewer_without_an_event_city()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        await FeedKit.EventAsync(ctx, owner, city);
        foreach (var query in new[] { FeedKit.All(), FeedKit.All(sort: FeedSorts.Popular), FeedKit.All(city) })
        {
            var outcome = await FeedAsync(viewer, query);
            Assert.True(outcome.Ok, outcome.ErrorType);
        }
    }

    [IntegrationFact]
    public async Task Soonest_carries_plans_for_everybody_and_events_by_scope()
    {
        var city = FeedKit.NewCity();
        var other = FeedKit.NewCity();
        var (inCity, owner) = await PeopleAsync(viewerEventCity: city);
        var (nowhere, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var soon = DateTime.UtcNow.AddMinutes(30);
        var plan = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, Today, Today));
        var evHere = await FeedKit.EventAsync(ctx, owner, city, t => At(t, soon));
        var evThere = await FeedKit.EventAsync(ctx, owner, other, t => At(t, soon.AddMinutes(1)));
        var query = FeedKit.All() with { Limit = OutingLimits.PageMax };

        var cityView = await IdsAsync(inCity, query);
        Assert.Contains(plan, cityView);
        Assert.Contains(evHere, cityView);
        Assert.DoesNotContain(evThere, cityView);

        var plain = await IdsAsync(nowhere, query);
        Assert.Contains(plan, plain);
        Assert.DoesNotContain(evHere, plain);
        Assert.DoesNotContain(evThere, plain);

        var travel = await IdsAsync(nowhere, query, plus: true);
        Assert.Contains(evHere, travel);
        Assert.Contains(evThere, travel);
    }

    [IntegrationFact]
    public async Task Soonest_starts_today_while_a_city_list_keeps_a_trip_that_already_started()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var started = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, Today.AddDays(-1), Today.AddDays(2)));
        Assert.DoesNotContain(started, await IdsAsync(viewer, FeedKit.All() with { Limit = OutingLimits.PageMax }));
        Assert.Equal(new[] { started }, await IdsAsync(viewer, FeedKit.All(city)));
    }

    // ---------------------------------------------------------------- order and paging

    [IntegrationFact]
    public async Task A_city_list_is_ordered_by_feed_at()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync(viewerEventCity: city);
        await using var ctx = CreateContext();
        var d = Today.AddDays(5);
        var late = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(d, 18)));
        var early = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(d, 9)));
        var plan = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, d, d.AddDays(1)));
        var w = Today.AddDays(20);
        var rough = await FeedKit.RoughAsync(ctx, owner, city, t => Rough(t, w));
        var beforeRough = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(w.AddDays(-1), 12)));
        var afterRough = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(w.AddDays(1), 12)));

        Assert.Equal(new[] { plan, early, late, beforeRough, rough, afterRough }, await IdsAsync(viewer, FeedKit.All(city)));
    }

    [IntegrationFact]
    public async Task The_cursor_of_a_mixed_page_round_trips_on_feed_at()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var ids = new List<Guid>();
        for (var i = 0; i < OutingLimits.PageDefault + 5; i++)
            ids.Add(await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, Today.AddDays(1 + i), Today.AddDays(1 + i))));

        var first = await FeedAsync(viewer, FeedKit.All(city));
        Assert.Equal(ids.Take(OutingLimits.PageDefault), first.Page!.Items.Select(c => c.TripId));
        var next = first.Page.NextCursor;
        Assert.NotNull(next);
        Assert.True(KeysetCursor.TryRead(next, out var at, out var id, out var depth));
        Assert.Equal(2, depth);
        Assert.Equal(ids[OutingLimits.PageDefault - 1], id);
        Assert.Equal(IstTime.IstMidnightUtc(Today.AddDays(OutingLimits.PageDefault)), at);

        var second = await FeedAsync(viewer, FeedKit.All(city) with { Cursor = new FeedCursor(at, id, depth), CursorText = next });
        Assert.Equal(ids.Skip(OutingLimits.PageDefault), second.Page!.Items.Select(c => c.TripId));
        Assert.Null(second.Page.NextCursor);
    }

    [IntegrationFact]
    public async Task Popular_is_by_members_and_an_outing_without_members_is_absent()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var five = await FeedKit.PlanAsync(ctx, owner, city, change: t => { t.Seats = (short)OutingLimits.SeatsMax; t.MemberCount = (short)(OutingLimits.SeatsMax - 1); });
        var four = await FeedKit.PlanAsync(ctx, owner, city, change: t => { t.Seats = (short)OutingLimits.SeatsMax; t.MemberCount = (short)(OutingLimits.SeatsMax - 2); });
        var none = await FeedKit.PlanAsync(ctx, owner, city);

        var ids = await IdsAsync(viewer, FeedKit.All(sort: FeedSorts.Popular) with { Limit = OutingLimits.PopularPageMax });
        Assert.DoesNotContain(none, ids);
        Assert.Contains(five, ids);
        Assert.Contains(four, ids);
        Assert.True(ids.IndexOf(five) < ids.IndexOf(four));
        var page = (await FeedAsync(viewer, FeedKit.All(sort: FeedSorts.Popular))).Page!;
        Assert.Null(page.NextCursor);
    }

    // ---------------------------------------------------------------- dates of a city search

    [IntegrationFact]
    public async Task The_date_window_keeps_overlapping_plans_open_windows_and_events_on_a_day_inside()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync(viewerEventCity: city);
        await using var ctx = CreateContext();
        var from = Today.AddDays(10);
        var to = Today.AddDays(12);
        var endsOnFrom = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, from.AddDays(-2), from));
        var startsOnTo = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, to, to.AddDays(2)));
        var endsBefore = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, from.AddDays(-3), from.AddDays(-1)));
        var startsAfter = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, to.AddDays(1), to.AddDays(2)));
        var roughOpen = await FeedKit.RoughAsync(ctx, owner, city, t => Rough(t, from));
        var roughClosed = await FeedKit.RoughAsync(ctx, owner, city, t => Rough(t, from.AddDays(-1)));
        var eventFirstDay = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(from, 0, 5)));
        var eventLastDay = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(to, 23, 55)));
        var eventDayBefore = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(from.AddDays(-1), 23, 55)));
        var eventDayAfter = await FeedKit.EventAsync(ctx, owner, city, t => At(t, IstTime.AtUtc(to.AddDays(1), 0, 5)));

        var ids = await IdsAsync(viewer, FeedKit.All(city, from: from, to: to));
        Assert.Equal(new[] { endsOnFrom, startsOnTo, roughOpen, eventFirstDay, eventLastDay }.Order(), ids.Order());
        Assert.DoesNotContain(endsBefore, ids);
        Assert.DoesNotContain(startsAfter, ids);
        Assert.DoesNotContain(roughClosed, ids);
        Assert.DoesNotContain(eventDayBefore, ids);
        Assert.DoesNotContain(eventDayAfter, ids);
    }

    [IntegrationFact]
    public async Task Who_filters_a_dated_city_search_by_join_gender()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var women = await FeedKit.PlanAsync(ctx, owner, city, joinGender: JoinGenders.Women);
        await FeedKit.PlanAsync(ctx, owner, city);
        var start = Today.AddDays(10);
        Assert.Equal(new[] { women }, await IdsAsync(viewer, FeedKit.All(city, from: start, to: start.AddDays(2), who: JoinGenders.Women)));
    }

    // ---------------------------------------------------------------- privacy

    [IntegrationFact]
    public async Task Friends_and_invite_only_outings_are_never_in_a_new_shape()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync(viewerEventCity: city);
        await using var ctx = CreateContext();
        var friends = await FeedKit.PlanAsync(ctx, owner, city, OutingVisibilities.Friends,
            change: t => { t.MemberCount = 3; Exact(t, Today, Today); });
        var invite = await FeedKit.PlanAsync(ctx, owner, city, OutingVisibilities.InviteOnly,
            change: t => { t.MemberCount = 3; Exact(t, Today, Today); });
        foreach (var query in new[]
                 {
                     FeedKit.All(city), FeedKit.All() with { Limit = OutingLimits.PageMax },
                     FeedKit.All(sort: FeedSorts.Popular) with { Limit = OutingLimits.PopularPageMax },
                     FeedKit.All(city, from: Today, to: Today.AddDays(1)),
                 })
        {
            var ids = await IdsAsync(viewer, query, plus: true);
            Assert.DoesNotContain(friends, ids);
            Assert.DoesNotContain(invite, ids);
        }
    }

    // ---------------------------------------------------------------- district events and the district gate

    [IntegrationFact]
    public async Task The_stored_own_district_is_open()
    {
        var city = FeedKit.NewCity();
        Guid district;
        await using (var seed = CreateContext()) district = await DistrictAsync(seed);
        var (viewer, owner) = await PeopleAsync(viewerDistrict: district);
        await using var ctx = CreateContext();
        var early = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = district; At(t, DateTime.UtcNow.AddDays(1)); });
        var late = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = district; At(t, DateTime.UtcNow.AddDays(2)); });
        await FeedKit.PlanAsync(ctx, owner, city, change: t => t.DistrictId = district);
        var districts = new FeedKit.Districts().With(city, new() { Id = district, Name = "Test district" });

        var outcome = await FeedAsync(viewer, FeedKit.DistrictEvents(district), districts: districts);
        Assert.True(outcome.Ok, outcome.ErrorType);
        Assert.Equal(new[] { early, late }, outcome.Page!.Items.Select(i => i.TripId));
    }

    [IntegrationFact]
    public async Task Another_district_needs_travel_mode()
    {
        var mine = FeedKit.Districts.New("Mine");
        var theirs = FeedKit.Districts.New("Theirs");
        var (viewer, _) = await PeopleAsync(viewerDistrict: mine.Id);
        var districts = new FeedKit.Districts().With(FeedKit.NewCity(), mine).With(FeedKit.NewCity(), theirs);

        var free = await FeedAsync(viewer, FeedKit.DistrictEvents(theirs.Id), districts: districts);
        Assert.Equal(SocialErrorTypes.PlusRequired, free.ErrorType);
        Assert.Contains("travelMode", System.Text.Json.JsonSerializer.Serialize(free.ErrorData));

        var plus = await FeedAsync(viewer, FeedKit.DistrictEvents(theirs.Id), plus: true, districts: districts);
        Assert.True(plus.Ok, plus.ErrorType);
    }

    [IntegrationFact]
    public async Task An_unknown_or_inactive_district_is_invalid_area()
    {
        var (viewer, _) = await PeopleAsync(viewerEventCity: FeedKit.NewCity());
        var outcome = await FeedAsync(viewer, FeedKit.DistrictEvents(Guid.NewGuid()), plus: true, districts: new FeedKit.Districts());
        Assert.Equal(SocialErrorTypes.InvalidArea, outcome.ErrorType);
        Assert.Contains("districtId", System.Text.Json.JsonSerializer.Serialize(outcome.ErrorData));
    }

    [IntegrationFact]
    public async Task Without_an_own_district_another_district_is_location_required()
    {
        var (viewer, _) = await PeopleAsync();
        var theirs = FeedKit.Districts.New("Theirs");
        var districts = new FeedKit.Districts().With(FeedKit.NewCity(), theirs);
        var outcome = await FeedAsync(viewer, FeedKit.DistrictEvents(theirs.Id), districts: districts);
        Assert.Equal(SocialErrorTypes.LocationRequired, outcome.ErrorType);
    }

    [IntegrationFact]
    public async Task The_district_of_the_event_city_centre_is_not_the_own_district()
    {
        var city = FeedKit.NewCity();
        var centre = FeedKit.Districts.New("Centre");
        var standing = FeedKit.Districts.New("Standing");
        var districts = new FeedKit.Districts().With(city, centre).With(FeedKit.NewCity(), standing);

        var (located, _) = await PeopleAsync(viewerEventCity: city, viewerDistrict: standing.Id);
        Assert.True((await FeedAsync(located, FeedKit.DistrictEvents(standing.Id), districts: districts)).Ok);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await FeedAsync(located, FeedKit.DistrictEvents(centre.Id), districts: districts)).ErrorType);

        var (cityOnly, _) = await PeopleAsync(viewerEventCity: city);
        Assert.Equal(SocialErrorTypes.LocationRequired, (await FeedAsync(cityOnly, FeedKit.DistrictEvents(centre.Id), districts: districts)).ErrorType);
    }

    [IntegrationFact]
    public async Task The_phone_sent_last_district_never_opens_a_district()
    {
        var mine = FeedKit.Districts.New("Mine");
        var (viewer, _) = await PeopleAsync(viewerDistrict: mine.Id);
        await using var ctx = CreateContext();
        var theirs = await DistrictAsync(ctx);
        var profile = await ctx.Set<UserProfile>().FirstAsync(p => p.UserId == viewer);
        profile.LastDistrictId = theirs;
        profile.LastDistrictAt = DateTime.UtcNow;
        await ctx.SaveChangesAsync();
        var districts = new FeedKit.Districts().With(FeedKit.NewCity(), mine).With(FeedKit.NewCity(), new() { Id = theirs, Name = "Theirs" });

        var outcome = await FeedAsync(viewer, FeedKit.DistrictEvents(theirs), districts: districts);
        Assert.Equal(SocialErrorTypes.PlusRequired, outcome.ErrorType);
    }

    // ---------------------------------------------------------------- IExploreFeed

    [IntegrationFact]
    public async Task Cards_keep_the_order_of_the_ids_drop_what_fails_the_overlay_and_run_nothing_for_no_ids()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var seed = CreateContext();
        var a = await FeedKit.PlanAsync(seed, owner, city);
        var b = await FeedKit.PlanAsync(seed, owner, city);
        var mine = await FeedKit.PlanAsync(seed, viewer, city);
        var friends = await FeedKit.PlanAsync(seed, owner, city, OutingVisibilities.Friends);

        await using var ctx = Db.CreateCountingContext(out var counter);
        var reader = FeedKit.Reader(Db, ctx);
        Assert.Empty(await reader.CardsAsync(viewer, []));
        Assert.Equal(0, counter.Count);
        var cards = await reader.CardsAsync(viewer, [b, mine, friends, a]);
        Assert.Equal(new[] { b, a }, cards.Select(c => c.TripId));
        Assert.Equal(1, counter.Count);
    }
}
