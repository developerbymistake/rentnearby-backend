using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Utils;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

public class MixedFeedIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static DateOnly Today => IstTime.TodayIst(DateTime.UtcNow);

    // The district resolver of this test: the districts HomeAsync registered.
    private readonly FeedKit.Districts _districts = new();

    // A district of its own that the city stands for.
    private async Task<Guid> HomeAsync(long city)
    {
        await using var ctx = CreateContext();
        var district = await FeedKit.DistrictRowAsync(ctx);
        _districts.With(city, district);
        return district.Id;
    }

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
        return await FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4, plus), districts: districts ?? _districts).FeedAsync(viewer, query);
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
        => (await FeedKit.DistrictRowAsync(ctx, active)).Id;

    // ---------------------------------------------------------------- event scope

    [IntegrationFact]
    public async Task A_city_list_has_public_events_only_of_the_own_district_or_with_travel_mode()
    {
        var city = FeedKit.NewCity();
        var other = FeedKit.NewCity();
        var here = await HomeAsync(city);
        var there = await HomeAsync(other);
        var (own, owner) = await PeopleAsync(viewerEventCity: city, viewerDistrict: here);
        var (elsewhere, _) = await PeopleAsync(viewerEventCity: other, viewerDistrict: there);
        var (nowhere, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var plan = await FeedKit.PlanAsync(ctx, owner, city);
        var ev = await FeedKit.EventAsync(ctx, owner, city, t => t.DistrictId = here);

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
        var here = await HomeAsync(city);
        var there = await HomeAsync(other);
        var (inCity, owner) = await PeopleAsync(viewerEventCity: city, viewerDistrict: here);
        var (nowhere, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var soon = DateTime.UtcNow.AddMinutes(30);
        var plan = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, Today, Today));
        var evHere = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, soon); });
        var evThere = await FeedKit.EventAsync(ctx, owner, other, t => { t.DistrictId = there; At(t, soon.AddMinutes(1)); });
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
        var here = await HomeAsync(city);
        var (viewer, owner) = await PeopleAsync(viewerEventCity: city, viewerDistrict: here);
        await using var ctx = CreateContext();
        var d = Today.AddDays(5);
        var late = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(d, 18)); });
        var early = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(d, 9)); });
        var plan = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, d, d.AddDays(1)));
        var w = Today.AddDays(20);
        var rough = await FeedKit.RoughAsync(ctx, owner, city, t => Rough(t, w));
        var beforeRough = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(w.AddDays(-1), 12)); });
        var afterRough = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(w.AddDays(1), 12)); });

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

    // Follows the popular cursors (shared test database: other tests' outings are in the same list) until wanted are all seen.
    private async Task<List<Guid>> WalkPopularAsync(Guid viewer, IReadOnlyCollection<Guid> wanted)
    {
        var seen = new List<Guid>();
        var query = FeedKit.All(sort: FeedSorts.Popular) with { Limit = OutingLimits.PopularPageMax };
        for (var page = 1; page <= 500; page++)
        {
            var outcome = await FeedAsync(viewer, query);
            Assert.True(outcome.Ok, outcome.ErrorType);
            Assert.InRange(outcome.Page!.Items.Count, 0, ListPaging.PageSize);
            seen.AddRange(outcome.Page.Items.Select(i => i.TripId));
            var next = outcome.Page.NextCursor;
            if (next is null || wanted.All(seen.Contains)) return seen;
            Assert.True(KeysetCursor.TryReadList(next, OutingFeedKeys.PopularList(null), out var members, out var ticks, out var id, out var depth));
            query = query with { Cursor = new FeedCursor(new DateTime(ticks, DateTimeKind.Utc), id, depth, (int)members), CursorText = next };
        }
        return seen;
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

        var ids = await WalkPopularAsync(viewer, [five, four]);
        Assert.DoesNotContain(none, ids);
        Assert.Contains(five, ids);
        Assert.Contains(four, ids);
        Assert.True(ids.IndexOf(five) < ids.IndexOf(four));
    }

    // 45 outings with equal member counts and equal feed times across the page edges: each once, none lost.
    [IntegrationFact]
    public async Task Popular_pages_past_equal_members_and_times_without_a_repeat()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var mine = new List<Guid>();
        for (var i = 0; i < 45; i++)
        {
            var day = Today.AddDays(3 + i % 2);
            mine.Add(await FeedKit.PlanAsync(ctx, owner, city, change: t =>
            {
                t.Seats = (short)OutingLimits.SeatsMax;
                t.MemberCount = (short)(OutingLimits.SeatsMax - 3);
                Exact(t, day, day);
            }));
        }

        var ids = await WalkPopularAsync(viewer, mine);
        Assert.All(mine, id => Assert.Contains(id, ids));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    // ---------------------------------------------------------------- near a city

    // Each test gets its own far-away spot, so no other test's city is inside its radius.
    private static (long Centre, long Near, long Mid, FeedKit.Catalog Catalog) Area()
    {
        var (centre, near, mid) = (FeedKit.NewCity(), FeedKit.NewCity(), FeedKit.NewCity());
        var lat = -60 + Random.Shared.NextDouble() * 20;
        var lng = -150 + Random.Shared.NextDouble() * 100;
        return (centre, near, mid, new FeedKit.Catalog(
            new TripCityInfo { CityKey = centre, Latitude = lat, Longitude = lng },
            new TripCityInfo { CityKey = near, Latitude = lat + 0.2, Longitude = lng },     // about 22 km
            new TripCityInfo { CityKey = mid, Latitude = lat + 0.9, Longitude = lng }));    // about 100 km
    }

    [IntegrationFact]
    public async Task Near_a_city_is_free_leaves_the_city_out_and_keeps_the_event_rule()
    {
        var (centre, near, mid, catalog) = Area();
        var nearDistrict = await HomeAsync(near);
        var midDistrict = await HomeAsync(mid);
        var (viewer, owner) = await PeopleAsync(viewerEventCity: near, viewerDistrict: nearDistrict);
        var (stranger, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var here = await FeedKit.PlanAsync(ctx, owner, centre, change: t => Exact(t, Today.AddDays(1), Today.AddDays(1)));
        var a = await FeedKit.PlanAsync(ctx, owner, near, change: t => Exact(t, Today.AddDays(2), Today.AddDays(2)));
        var b = await FeedKit.PlanAsync(ctx, owner, mid, change: t => Exact(t, Today.AddDays(3), Today.AddDays(3)));
        var ev = await FeedKit.EventAsync(ctx, owner, near, t => { t.DistrictId = nearDistrict; At(t, IstTime.AtUtc(Today.AddDays(4), 12)); });
        var farEvent = await FeedKit.EventAsync(ctx, owner, mid, t => { t.DistrictId = midDistrict; At(t, IstTime.AtUtc(Today.AddDays(4), 13)); });
        var query = FeedKit.All(centre) with { Around = true };

        async Task<List<Guid>> Ids(Guid who, bool plus = false)
        {
            await using var read = CreateContext();
            var outcome = await FeedKit.Reader(Db, read, SocialTestSeams.Limits(4, plus), catalog: catalog, districts: _districts)
                .FeedAsync(who, query);
            Assert.True(outcome.Ok, outcome.ErrorType);
            return outcome.Page!.Items.Select(i => i.TripId).ToList();
        }

        Assert.Equal(new[] { a, b }, await Ids(stranger));
        Assert.Equal(new[] { a, b, ev }, await Ids(viewer));
        // Travel mode: events inside the events radius only (the one 100 km away is not).
        Assert.Equal(new[] { a, b, ev }, await Ids(stranger, plus: true));
        Assert.DoesNotContain(here, await Ids(stranger, plus: true));
        Assert.DoesNotContain(farEvent, await Ids(stranger, plus: true));
    }

    [IntegrationFact]
    public async Task Near_a_city_pages_by_twenty_with_dates_and_an_unknown_city_is_empty()
    {
        var (centre, near, mid, catalog) = Area();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        var mine = new List<Guid>();
        for (var i = 0; i < 45; i++)
        {
            var day = Today.AddDays(5 + i % 3);
            mine.Add(await FeedKit.PlanAsync(ctx, owner, i % 2 == 0 ? near : mid, change: t => Exact(t, day, day)));
        }
        var outside = await FeedKit.PlanAsync(ctx, owner, near, change: t => Exact(t, Today.AddDays(40), Today.AddDays(40)));

        await using var read = CreateContext();
        var reader = FeedKit.Reader(Db, read, catalog: catalog);
        var query = FeedKit.All(centre, from: Today.AddDays(5), to: Today.AddDays(7)) with { Around = true, Limit = OutingLimits.PageMax };
        var seen = new List<Guid>();
        for (var page = 0; page < 5; page++)
        {
            var answer = (await reader.FeedAsync(viewer, query)).Page!;
            Assert.InRange(answer.Items.Count, 0, ListPaging.PageSize);
            seen.AddRange(answer.Items.Select(i => i.TripId));
            if (answer.NextCursor is null) break;
            Assert.True(KeysetCursor.TryRead(answer.NextCursor, out var at, out var id, out var depth));
            query = query with { Cursor = new FeedCursor(at, id, depth), CursorText = answer.NextCursor };
        }
        Assert.Equal(45, seen.Count);
        Assert.Equal(mine.Order(), seen.Order());
        Assert.DoesNotContain(outside, seen);

        var unknown = (await reader.FeedAsync(viewer, FeedKit.All(FeedKit.NewCity()) with { Around = true })).Page!;
        Assert.Empty(unknown.Items);
        Assert.Null(unknown.NextCursor);
    }

    // ---------------------------------------------------------------- card cover

    [IntegrationFact]
    public async Task A_card_shows_the_photo_of_its_own_spot_else_the_city_cover()
    {
        var city = FeedKit.NewCity();
        var (viewer, owner) = await PeopleAsync();
        await using var ctx = CreateContext();
        const string host = "https://res.cloudinary.com/x/image/upload/";
        var withPhoto = await FeedKit.PlanAsync(ctx, owner, city,
            change: t => { Exact(t, Today.AddDays(1), Today.AddDays(1)); t.PlaceRef = "spot:s3"; });
        var without = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, Today.AddDays(2), Today.AddDays(2)));
        TripPlace Place(short position, string? image) => new()
        {
            Id = Guid.NewGuid(), TripId = withPhoto, SpotId = "s" + position, Name = "Spot", Category = "temple",
            Latitude = 29.38, Longitude = 79.45, ImageUrl = image, Position = position, CreatedAt = DateTime.UtcNow,
        };
        ctx.Set<TripPlace>().AddRange(Place(3, host + "third.jpg"), Place(1, null), Place(2, host + "second.jpg"));
        await ctx.SaveChangesAsync();
        var catalog = new FeedKit.Catalog(new TripCityInfo { CityKey = city, CoverUrl = host + "city.jpg" });

        await using var read = CreateContext();
        var page = (await FeedKit.Reader(Db, read, catalog: catalog).FeedAsync(viewer, FeedKit.All(city))).Page!;
        Assert.Equal(CloudinaryThumb.Apply(host + "third.jpg", CloudinaryThumb.SpotCard), page.Items.Single(c => c.TripId == withPhoto).CoverUrl);
        Assert.Equal(host + "city.jpg", page.Items.Single(c => c.TripId == without).CoverUrl);

        await using var plain = CreateContext();
        var bare = (await FeedKit.Reader(Db, plain).FeedAsync(viewer, FeedKit.All(city))).Page!;
        Assert.Null(bare.Items.Single(c => c.TripId == without).CoverUrl);
    }

    // ---------------------------------------------------------------- dates of a city search

    [IntegrationFact]
    public async Task The_date_window_keeps_overlapping_plans_open_windows_and_events_on_a_day_inside()
    {
        var city = FeedKit.NewCity();
        var here = await HomeAsync(city);
        var (viewer, owner) = await PeopleAsync(viewerEventCity: city, viewerDistrict: here);
        await using var ctx = CreateContext();
        var from = Today.AddDays(10);
        var to = Today.AddDays(12);
        var endsOnFrom = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, from.AddDays(-2), from));
        var startsOnTo = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, to, to.AddDays(2)));
        var endsBefore = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, from.AddDays(-3), from.AddDays(-1)));
        var startsAfter = await FeedKit.PlanAsync(ctx, owner, city, change: t => Exact(t, to.AddDays(1), to.AddDays(2)));
        var roughOpen = await FeedKit.RoughAsync(ctx, owner, city, t => Rough(t, from));
        var roughClosed = await FeedKit.RoughAsync(ctx, owner, city, t => Rough(t, from.AddDays(-1)));
        var eventFirstDay = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(from, 0, 5)); });
        var eventLastDay = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(to, 23, 55)); });
        var eventDayBefore = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(from.AddDays(-1), 23, 55)); });
        var eventDayAfter = await FeedKit.EventAsync(ctx, owner, city, t => { t.DistrictId = here; At(t, IstTime.AtUtc(to.AddDays(1), 0, 5)); });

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
    public async Task Friends_and_invite_only_outings_are_never_in_a_new_shape_of_a_stranger()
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
        Assert.Equal(new[] { b, mine, a }, cards.Select(c => c.TripId));
        Assert.Equal(OutingMyStates.Owner, cards[1].MyState);
        Assert.Equal(1, counter.Count);
    }
}
