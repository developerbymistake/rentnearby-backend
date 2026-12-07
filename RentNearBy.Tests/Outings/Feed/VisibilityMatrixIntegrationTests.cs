using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

public class VisibilityMatrixIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static DateOnly Today => IstTime.TodayIst(DateTime.UtcNow);

    private readonly FeedKit.Districts _districts = new();
    private readonly FeedCacheTests.MemoryStore _store = new();

    private sealed record Place(long City, long Next, Guid District, FeedKit.Catalog Catalog);

    private async Task<Place> PlaceAsync()
    {
        var (city, next) = (FeedKit.NewCity(), FeedKit.NewCity());
        await using var ctx = CreateContext();
        var district = await FeedKit.DistrictRowAsync(ctx);
        _districts.With(city, district);
        var lat = -60 + Random.Shared.NextDouble() * 20;
        var lng = -150 + Random.Shared.NextDouble() * 100;
        return new Place(city, next, district.Id, new FeedKit.Catalog(
            new TripCityInfo { CityKey = city, Latitude = lat, Longitude = lng },
            new TripCityInfo { CityKey = next, Latitude = lat + 0.2, Longitude = lng }));
    }

    private async Task<Guid> PersonAsync(Place home)
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, SocialGenders.Male, eventCityKey: home.City, ownDistrictId: home.District);
        return id;
    }

    private async Task<Guid> PlanAsync(Guid owner, Place at, string visibility, Action<Trip>? change = null)
    {
        await using var ctx = CreateContext();
        return await FeedKit.PlanAsync(ctx, owner, at.City, visibility, change: t =>
        {
            t.StartDate = Today.AddDays(3);
            t.EndDate = Today.AddDays(4);
            t.EndsAt = OutingClock.EndsAtExact(Today.AddDays(4));
            change?.Invoke(t);
        });
    }

    private async Task<Guid> EventAsync(Guid owner, Place at, string visibility, Action<Trip>? change = null)
    {
        await using var ctx = CreateContext();
        return await FeedKit.EventAsync(ctx, owner, at.City, t =>
        {
            t.DistrictId = at.District;
            t.Visibility = visibility;
            change?.Invoke(t);
        });
    }

    private async Task<T> ReadAsync<T>(Place at, Func<OutingFeedReader, Task<T>> read, bool travelMode = false)
    {
        await using var ctx = CreateContext();
        return await read(FeedKit.Reader(Db, ctx, SocialTestSeams.Limits(4, travelMode), _store, at.Catalog, districts: _districts));
    }

    private readonly DateTime _started = DateTime.UtcNow;

    private bool PastOwnRows(FeedQuery query, FeedCursor at)
    {
        if (query.CityKey is not null || query.DistrictId is not null) return false;
        var created = _started.AddHours(-3);
        if (query.Kind == OutingKinds.Plan) return at.At < created;
        if (query.Sort == FeedSorts.Popular) return at.Members == 0 && at.At < created;
        return at.At > _started.AddDays(40);
    }

    // Every page of a list, following the cursors the way a client does.
    private async Task<List<Guid>> WalkAsync(Place at, Guid viewer, FeedQuery query, bool travelMode = false)
    {
        var seen = new List<Guid>();
        var popular = query.Sort == FeedSorts.Popular;
        for (var request = 0; request < 1000; request++)
        {
            var outcome = await ReadAsync(at, r => r.FeedAsync(viewer, query), travelMode);
            Assert.True(outcome.Ok, outcome.ErrorType);
            seen.AddRange(outcome.Page!.Items.Select(i => i.TripId));
            if (outcome.Page.NextCursor is not { } next) return seen;
            Assert.True(OutingFeedReader.TryReadCursors(next, popular, query.Who, out var page, out var text, out var position));
            if (PastOwnRows(query, (position ?? page)!)) return seen;
            query = query with { Cursor = page, CursorText = text, Position = position };
        }
        throw new InvalidOperationException("The list never ended.");
    }

    // A rail as the home screen shows it: the ids, then the overlay.
    private Task<List<Guid>> ShownAsync(Place at, Guid viewer, Func<OutingFeedReader, Task<IReadOnlyList<Guid>>> ids)
        => ReadAsync(at, async r => (await r.CardsAsync(viewer, await ids(r))).Select(c => c.TripId).ToList());

    // The lists that hold only the rows of the place (and the viewer's own).
    private async Task<Dictionary<string, List<Guid>>> PlaceListsAsync(Place at, Guid viewer)
    {
        var scope = EventScope.InDistrict(at.District);
        return new Dictionary<string, List<Guid>>
        {
            ["city"] = await WalkAsync(at, viewer, FeedKit.All(at.City)),
            ["city dates"] = await WalkAsync(at, viewer, FeedKit.All(at.City, from: Today, to: Today.AddDays(30))),
            ["around"] = await WalkAsync(at with { }, viewer, FeedKit.All(at.Next) with { Around = true }),
            ["join plans"] = await WalkAsync(at, viewer, FeedKit.Plans(at.City)),
            ["join events"] = await WalkAsync(at, viewer, FeedKit.Events(at.City)),
            ["happening"] = (await ReadAsync(at, r => r.DistrictEventsAsync(viewer, at.District, null, OutingLimits.PageDefault)))
                .Items.Select(i => i.TripId).ToList(),
            ["latest"] = await ShownAsync(at, viewer, r => r.LatestEventIdsAsync(viewer, scope)),
        };
    }

    // The global lists: other tests' rows are in them too, so only the rows of this test are looked at.
    private async Task<Dictionary<string, List<Guid>>> HomeListsAsync(Place at, Guid viewer, IReadOnlyCollection<Guid> mine)
    {
        var lists = new Dictionary<string, List<Guid>>
        {
            ["see all upcoming"] = await WalkAsync(at, viewer, FeedKit.All() with { Limit = OutingLimits.PageMax }),
            ["see all trending"] = await WalkAsync(at, viewer, FeedKit.All(sort: FeedSorts.Popular) with { Limit = OutingLimits.PopularPageMax }),
            ["join plans anywhere"] = await WalkAsync(at, viewer,
                new FeedQuery(OutingKinds.Plan, null, null, false, null, null, OutingLimits.PageDefault)),
            ["trending rail"] = await ShownAsync(at, viewer, r => r.RailIdsAsync(viewer, FeedSorts.Popular, OutingLimits.RailMax)),
            ["upcoming rail"] = await ShownAsync(at, viewer, r => r.RailIdsAsync(viewer, FeedSorts.Start, OutingLimits.RailMax)),
        };
        return lists.ToDictionary(l => l.Key, l => l.Value.Where(mine.Contains).ToList());
    }

    [IntegrationFact]
    public async Task Each_viewer_sees_exactly_his_rows_in_every_list_and_can_open_each_of_them()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var friend = await PersonAsync(at);
        var stranger = await PersonAsync(at);
        var blockedByOwner = await PersonAsync(at);
        var blocksOwner = await PersonAsync(at);
        var invitee = await PersonAsync(at);
        var member = await PersonAsync(at);
        var blocksMember = await PersonAsync(at);

        await using (var ctx = CreateContext())
            await FriendSeed.FriendsAsync(ctx, owner, [friend, blockedByOwner, blocksOwner, blocksMember]);

        var planP = await PlanAsync(owner, at, OutingVisibilities.Public);
        var planF = await PlanAsync(owner, at, OutingVisibilities.Friends);
        var planI = await PlanAsync(owner, at, OutingVisibilities.InviteOnly);
        var eventP = await EventAsync(owner, at, OutingVisibilities.Public);
        var eventF = await EventAsync(owner, at, OutingVisibilities.Friends);
        var eventI = await EventAsync(owner, at, OutingVisibilities.InviteOnly);
        var hidden = await EventAsync(owner, at, OutingVisibilities.Friends, t => t.HiddenByAdminAt = DateTime.UtcNow);
        var hiddenPublic = await PlanAsync(owner, at, OutingVisibilities.Public, t => t.HiddenByAdminAt = DateTime.UtcNow);
        var locked = await PlanAsync(owner, at, OutingVisibilities.Friends, t => t.LockedAt = DateTime.UtcNow);
        Guid[] every = [planP, planF, planI, eventP, eventF, eventI, hidden, hiddenPublic, locked];

        await using (var ctx = CreateContext())
        {
            await BuddySeed.MembersAsync(ctx, planI, owner, [invitee], TripMemberStatuses.Invited);
            await BuddySeed.MembersAsync(ctx, eventI, owner, [invitee], TripMemberStatuses.Invited);
            await BuddySeed.MembersAsync(ctx, planI, owner, [member]);
            await BuddySeed.MembersAsync(ctx, eventI, owner, [member]);
            await BuddySeed.MembersAsync(ctx, planF, owner, [member]);
            await FeedKit.BlockAsync(ctx, owner, blockedByOwner);
            await FeedKit.BlockAsync(ctx, blocksOwner, owner);
            await FeedKit.BlockAsync(ctx, blocksMember, member);
        }

        Guid[] all = [planP, planF, planI, eventP, eventF, eventI];
        var expected = new (string Name, Guid Id, Guid[] Sees)[]
        {
            ("owner", owner, all),
            ("friend", friend, [planP, planF, eventP, eventF]),
            ("stranger", stranger, [planP, eventP]),
            ("blocked by owner", blockedByOwner, []),
            ("blocks owner", blocksOwner, []),
            ("invitee", invitee, [planP, planI, eventP, eventI]),
            ("member", member, [planP, planF, planI, eventP, eventI]),
            // A friend who blocked a member loses exactly the outings that member is in.
            ("blocks a member", blocksMember, [planP, eventP, eventF]),
        };

        Guid[] plans = [planP, planF, planI];
        Guid[] events = [eventP, eventF, eventI];
        foreach (var (name, viewer, sees) in expected)
        {
            var lists = await PlaceListsAsync(at, viewer);
            foreach (var (list, ids) in lists.Concat(await HomeListsAsync(at, viewer, every)))
            {
                var kinds = list switch
                {
                    "join plans" or "join plans anywhere" or "see all upcoming" or "see all trending" => sees.Where(plans.Contains),
                    "join events" or "happening" or "latest" => sees.Where(events.Contains),
                    _ => sees,
                };
                Assert.Equal(ids.Count, ids.Distinct().Count());
                // A rail is one page of a shared list, and the most-members list is global: nothing forbidden is the claim there.
                if (list is "trending rail" or "upcoming rail")
                    Assert.True(ids.All(id => sees.Contains(id) && plans.Contains(id)), $"{name} / {list} shows a forbidden row or an event");
                else
                    Assert.True(kinds.Order().SequenceEqual(ids.Order()), $"{name} / {list}: expected {kinds.Count()}, got {ids.Count}");
            }

            await using var ctx = CreateContext();
            var gate = new OutingAccessGate(ctx);
            foreach (var id in sees) Assert.True(await gate.CanSeeAsync(viewer, id), $"{name} cannot open a listed outing");
        }
    }

    [IntegrationFact]
    public async Task A_card_says_who_the_outing_is_for()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var friend = await PersonAsync(at);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var open = await PlanAsync(owner, at, OutingVisibilities.Public);
        var friends = await PlanAsync(owner, at, OutingVisibilities.Friends);

        var page = (await ReadAsync(at, r => r.FeedAsync(friend, FeedKit.All(at.City)))).Page!;
        Assert.Equal(OutingVisibilities.WirePublic, page.Items.Single(i => i.TripId == open).Visibility);
        Assert.Equal(OutingVisibilities.ToWire(OutingVisibilities.Friends), page.Items.Single(i => i.TripId == friends).Visibility);
    }

    // The friend asks first and fills the shared page; the stranger reads the same key afterwards.
    [IntegrationFact]
    public async Task The_shared_cache_never_holds_a_friends_or_private_id()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var friend = await PersonAsync(at);
        var stranger = await PersonAsync(at);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var open = await EventAsync(owner, at, OutingVisibilities.Public);
        var friends = await EventAsync(owner, at, OutingVisibilities.Friends);
        var own = await EventAsync(owner, at, OutingVisibilities.InviteOnly);

        foreach (var viewer in new[] { friend, owner })
        {
            await PlaceListsAsync(at, viewer);
            await HomeListsAsync(at, viewer, [open, friends, own]);
        }
        var stored = string.Join('\n', _store.Values.Values);
        Assert.Contains(open.ToString("N"), stored);
        Assert.DoesNotContain(friends.ToString("N"), stored);
        Assert.DoesNotContain(own.ToString("N"), stored);

        foreach (var (list, ids) in await PlaceListsAsync(at, stranger))
        {
            Assert.DoesNotContain(friends, ids);
            Assert.DoesNotContain(own, ids);
        }

        // Made friends-only while the cached public pages still hold it: friend and owner see it once, the stranger no more.
        await using (var ctx = CreateContext())
            await ctx.Trips.Where(t => t.Id == open).ExecuteUpdateAsync(s => s.SetProperty(t => t.Visibility, OutingVisibilities.Friends));
        foreach (var viewer in new[] { friend, owner })
            foreach (var (list, ids) in await PlaceListsAsync(at, viewer))
                Assert.True(ids.Count == ids.Distinct().Count(), list);
        foreach (var (list, ids) in await PlaceListsAsync(at, stranger))
            Assert.DoesNotContain(open, ids);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Paging_a_list_of_public_and_personal_rows_gives_each_once_in_order(int limit)
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var friend = await PersonAsync(at);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var kinds = "PPFFFPFPPPFF";
        var soonest = new List<Guid>();
        for (var i = 0; i < kinds.Length; i++)
        {
            var visibility = kinds[i] == 'P' ? OutingVisibilities.Public : OutingVisibilities.Friends;
            var n = i;
            soonest.Add(await PlanAsync(owner, at, visibility, t =>
            {
                t.StartDate = Today.AddDays(2 + n);
                t.EndDate = Today.AddDays(2 + n);
                t.EndsAt = OutingClock.EndsAtExact(Today.AddDays(2 + n));
                t.CreatedAt = DateTime.UtcNow.AddMinutes(-100 + n);
                t.MemberCount = (short)(n % 3);
            }));
        }

        Assert.Equal(soonest, await WalkAsync(at, friend, FeedKit.All(at.City) with { Limit = limit }));
        Assert.Equal(soonest.AsEnumerable().Reverse(), await WalkAsync(at, friend, FeedKit.Plans(at.City) with { Limit = limit }));
        var popular = await WalkAsync(at, friend, FeedKit.All(sort: FeedSorts.Popular) with { Limit = limit == 1 ? 7 : OutingLimits.PopularPageMax });
        Assert.Equal(popular.Count, popular.Distinct().Count());
        Assert.All(soonest, id => Assert.Contains(id, popular));
    }

    [IntegrationFact]
    public async Task The_women_and_near_shapes_merge_a_friends_rows_for_him_only()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var friend = await PersonAsync(at);
        var stranger = await PersonAsync(at);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var plan = await PlanAsync(owner, at, OutingVisibilities.Friends, t => t.JoinGender = JoinGenders.Women);
        var happening = await EventAsync(owner, at, OutingVisibilities.Friends);
        Guid[] every = [plan, happening];

        var women = new FeedQuery(OutingKinds.Plan, null, JoinGenders.Women, false, null, null, OutingLimits.PageMax);
        var nearPlans = new FeedQuery(OutingKinds.Plan, at.City, null, true, null, null, OutingLimits.PageDefault);
        var nearEvents = new FeedQuery(OutingKinds.Event, at.City, null, true, null, null, OutingLimits.PageDefault);
        foreach (var (query, only) in new[] { (women, plan), (nearPlans, plan), (nearEvents, happening) })
        {
            Assert.Equal(new[] { only }, (await WalkAsync(at, friend, query, query.Near)).Where(every.Contains));
            Assert.Empty((await WalkAsync(at, stranger, query, query.Near)).Where(every.Contains));
        }
    }

    // 15-c, 15-d, 15-e: a viewer of district B and a friend, an own and a stranger's event of district A.
    [IntegrationFact]
    public async Task Area_home_lists_take_friends_events_public_too_from_any_district_explore_and_join_only_that_district()
    {
        var a = await PlaceAsync();
        var b = await PlaceAsync();
        var owner = await PersonAsync(a);
        var viewer = await PersonAsync(b);
        var other = await PersonAsync(a);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [viewer]);
        var friendEvent = await EventAsync(owner, a, OutingVisibilities.Friends);
        var friendPublic = await EventAsync(owner, a, OutingVisibilities.Public);
        var stranger = await EventAsync(other, a, OutingVisibilities.Public);
        var friendPlan = await PlanAsync(owner, a, OutingVisibilities.Friends);
        var ownAway = await EventAsync(viewer, a, OutingVisibilities.Public);
        Guid[] every = [friendEvent, friendPublic, stranger, friendPlan, ownAway];

        var home = await HomeListsAsync(b, viewer, every);
        // Owner order 2026-12-05: a friend's PUBLIC event of another district is on Home and its see-all too; a stranger's is not.
        Assert.Equal(new[] { friendEvent, friendPublic, friendPlan, ownAway }.Order(), home["see all upcoming"].Order());
        Assert.Equal(new[] { friendEvent, friendPublic, friendPlan, ownAway }.Order(), home["see all trending"].Order());
        Assert.Equal(new[] { friendPlan }, home["join plans anywhere"]);
        var latest = await ShownAsync(b, viewer, r => r.LatestEventIdsAsync(viewer, EventScope.InDistrict(b.District)));
        Assert.Equal(new[] { friendEvent, friendPublic, ownAway }.Order(), latest.Where(every.Contains).Order());

        var happeningB = await ReadAsync(b, r => r.DistrictEventsAsync(viewer, b.District, null, OutingLimits.PageDefault));
        Assert.Empty(happeningB.Items);
        Assert.Empty(await WalkAsync(b, viewer, FeedKit.Events(b.City)));

        // A city list of district B never carries a stranger's event of district A that names a city of B.
        var misplaced = await EventAsync(other, b, OutingVisibilities.Public, t => t.DistrictId = a.District);
        Assert.DoesNotContain(misplaced, await WalkAsync(b, viewer, FeedKit.All(b.City)));

        // kind=event answers the district it lists; a point outside every district is an empty page without one.
        var mine = await ReadAsync(b, r => r.FeedAsync(viewer, FeedKit.Events(b.City)));
        Assert.Equal(b.District, mine.District!.Id);
        Guid nowhere;
        await using (var ctx = CreateContext())
        {
            nowhere = (await BuddySeed.UsersAsync(ctx, 1))[0];
            await SocialSeed.ProfileAsync(ctx, nowhere, SocialGenders.Male, eventCityKey: b.City);
        }
        var outside = await ReadAsync(b, r => r.FeedAsync(nowhere, FeedKit.Events(b.City)));
        Assert.True(outside.Ok, outside.ErrorType);
        Assert.Null(outside.District);
        Assert.Empty(outside.Page!.Items);

        // Travel mode: district A shows its public events to him as well.
        var happeningA = await ReadAsync(a, r => r.DistrictEventsAsync(viewer, a.District, null, OutingLimits.PageDefault), travelMode: true);
        Assert.Equal(new[] { friendEvent, friendPublic, stranger, ownAway, misplaced }.Order(), happeningA.Items.Select(i => i.TripId).Order());
    }

    // "Own: always": a public event of his own outside his district stays on every city and around list of that city.
    [IntegrationFact]
    public async Task Own_public_event_of_another_district_is_on_the_city_and_around_lists_once_and_never_on_district_lists()
    {
        var a = await PlaceAsync();
        var b = await PlaceAsync();
        var viewer = await PersonAsync(b);
        var friend = await PersonAsync(a);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, friend, [viewer]);
        var ownAway = await EventAsync(viewer, a, OutingVisibilities.Public);
        var friendPublic = await EventAsync(friend, a, OutingVisibilities.Public);
        Guid[] every = [ownAway, friendPublic];

        var dated = FeedKit.All(a.City, from: Today, to: Today.AddDays(30));
        foreach (var query in new[] { FeedKit.All(a.City), dated, FeedKit.All(a.Next) with { Around = true }, dated with { CityKey = a.Next, Around = true } })
        {
            Assert.Equal(new[] { ownAway }, (await WalkAsync(a, viewer, query)).Where(every.Contains));
            // Travel mode: the shared page holds it already, it is not listed twice.
            Assert.Equal(every.Order(), (await WalkAsync(a, viewer, query, travelMode: true)).Where(every.Contains).Order());
        }

        Assert.Empty((await ReadAsync(b, r => r.DistrictEventsAsync(viewer, b.District, null, OutingLimits.PageDefault))).Items);
        Assert.Empty(await WalkAsync(b, viewer, FeedKit.Events(b.City)));
    }

    [IntegrationFact]
    public async Task Events_near_a_city_stay_inside_its_district()
    {
        var a = await PlaceAsync();
        var other = await PlaceAsync();
        var owner = await PersonAsync(a);
        var friend = await PersonAsync(a);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var inside = await EventAsync(owner, a, OutingVisibilities.Public);
        var outside = await EventAsync(owner, a, OutingVisibilities.Public, t => t.DistrictId = other.District);
        var friendOutside = await EventAsync(owner, a, OutingVisibilities.Friends, t => t.DistrictId = other.District);
        Guid[] every = [inside, outside, friendOutside];

        var near = new FeedQuery(OutingKinds.Event, a.City, null, true, null, null, OutingLimits.PageDefault);
        Assert.Equal(new[] { inside }, (await WalkAsync(a, friend, near, travelMode: true)).Where(every.Contains));
    }

    // 15-c: a friend's item is really ON the rails and the "starts soon" see-all, not only absent for others.
    [IntegrationFact]
    public async Task A_friends_items_appear_on_the_trending_and_upcoming_rails_and_the_days_limited_list()
    {
        var a = await PlaceAsync();
        var b = await PlaceAsync();
        var owner = await PersonAsync(a);
        var viewer = await PersonAsync(b);
        var stranger = await PersonAsync(b);
        await using (var ctx = CreateContext()) await FriendSeed.FriendsAsync(ctx, owner, [viewer]);
        // Ids below every random one and the earliest possible sort keys: first on the rail whatever else the database holds.
        static Guid First() => new("00000000-0000-0000-0000-" + Random.Shared.NextInt64(1, 0xFFFFFFFFFFFF).ToString("x12"));
        var popular = await PlanAsync(owner, a, OutingVisibilities.Friends, t =>
        {
            t.Id = First();
            t.StartDate = Today.AddDays(-30);
            t.EndDate = Today;
            t.EndsAt = OutingClock.EndsAtExact(Today);
            t.Seats = OutingLimits.SeatsMax;
            t.MemberCount = OutingLimits.SeatsMax;
        });
        var friendsEvent = await EventAsync(owner, a, OutingVisibilities.Friends, t => t.EventAt = DateTime.UtcNow.AddDays(1));
        var soon = await PlanAsync(owner, a, OutingVisibilities.Friends, t =>
        {
            t.Id = First();
            t.StartDate = Today;
        });
        var later = await PlanAsync(owner, a, OutingVisibilities.Friends, t =>
        {
            t.StartDate = Today.AddDays(OutingLimits.UpcomingDays + 5);
            t.EndDate = Today.AddDays(OutingLimits.UpcomingDays + 6);
            t.EndsAt = OutingClock.EndsAtExact(Today.AddDays(OutingLimits.UpcomingDays + 6));
        });
        var trendingRail = await ShownAsync(b, viewer, r => r.RailIdsAsync(viewer, FeedSorts.Popular, OutingLimits.RailMax));
        var upcomingRail = await ShownAsync(b, viewer, r => r.RailIdsAsync(viewer, FeedSorts.Start, OutingLimits.RailMax));
        Assert.Contains(popular, trendingRail);
        Assert.Contains(soon, upcomingRail);
        Assert.DoesNotContain(friendsEvent, trendingRail);
        Assert.DoesNotContain(friendsEvent, upcomingRail);
        var within = FeedKit.All() with { Limit = OutingLimits.PageMax, Days = OutingLimits.UpcomingDays };
        var listed = await WalkAsync(b, viewer, within);
        Assert.Contains(soon, listed);
        Assert.DoesNotContain(later, listed);
        Assert.DoesNotContain(friendsEvent, listed);
        Assert.Equal(listed.Count, listed.Distinct().Count());

        Guid[] every = [popular, soon, later];
        Assert.Empty((await WalkAsync(b, stranger, within)).Where(every.Contains));
        foreach (var sort in new[] { FeedSorts.Popular, FeedSorts.Start })
            Assert.Empty((await ShownAsync(b, stranger, r => r.RailIdsAsync(stranger, sort, OutingLimits.RailMax))).Where(every.Contains));
    }

    // 15-h, 15-i: joining and asking agree with the lists.
    [IntegrationFact]
    public async Task Join_and_request_follow_the_same_rule_as_the_lists()
    {
        var at = await PlaceAsync();
        var owner = await PersonAsync(at);
        var friend = await PersonAsync(at);
        var stranger = await PersonAsync(at);
        var blockedByOwner = await PersonAsync(at);
        var blocksOwner = await PersonAsync(at);
        await using (var ctx = CreateContext())
        {
            await FriendSeed.FriendsAsync(ctx, owner, [friend, blockedByOwner, blocksOwner]);
            await FeedKit.BlockAsync(ctx, owner, blockedByOwner);
            await FeedKit.BlockAsync(ctx, blocksOwner, owner);
        }

        foreach (var make in new Func<string, Task<Guid>>[] { v => PlanAsync(owner, at, v), v => EventAsync(owner, at, v) })
        {
            var open = await make(OutingVisibilities.Public);
            var friends = await make(OutingVisibilities.Friends);
            var invited = await make(OutingVisibilities.InviteOnly);
            var hidden = await make(OutingVisibilities.Friends);
            await using var ctx = CreateContext();
            await ctx.Trips.Where(t => t.Id == hidden).ExecuteUpdateAsync(s => s.SetProperty(t => t.HiddenByAdminAt, DateTime.UtcNow));
            var kit = new OutingJoinKit(ctx);
            async Task<string?> Send(Guid who, Guid trip)
            {
                var outcome = await kit.Joins.SendAsync(who, trip, new JoinRequestBody { ClientRequestId = Guid.NewGuid() });
                return outcome.Ok ? outcome.Value!.State : outcome.ErrorType;
            }

            Assert.Equal(OutingJoinStates.Joined, await Send(friend, friends));
            Assert.Equal(OutingJoinStates.Requested, await Send(friend, open));
            Assert.Equal(OutingJoinStates.Requested, await Send(stranger, open));
            foreach (var (who, trip) in new[]
                     {
                         (friend, invited), (friend, hidden), (stranger, friends), (stranger, invited), (stranger, hidden),
                         (blockedByOwner, open), (blockedByOwner, friends), (blockedByOwner, invited),
                         (blocksOwner, open), (blocksOwner, friends), (blocksOwner, invited),
                     })
                Assert.Equal(SocialErrorTypes.TripNotFound, await Send(who, trip));
        }
    }
}
