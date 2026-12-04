using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Integration.People;

// People going to a city on a real database: owners and Joined members of the public plans the viewer's own feed shows, one
// card per person, never a trip id; switch off = 2 people + a capped count; switch on = 20 per page to the last person.
// Needs RENTNEARBY_TEST_DB.
public class PeopleGoingIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static PeopleGoingQuery Query(long city, DateOnly? from = null, DateOnly? to = null, string sort = PeopleSorts.Active,
        string? active = null, string? gender = null, int? ageMin = null, int? ageMax = null)
        => new(city, from, to, sort, active, gender, ageMin, ageMax);

    private async Task<Guid> ViewerAsync(string gender = SocialGenders.Male)
    {
        await using var ctx = CreateContext();
        return await PeopleKit.PersonAsync(ctx, gender);
    }

    private async Task<PeopleGoingDto> GoingAsync(PeopleViewer viewer, PeopleGoingQuery query, ITripCityCatalog? catalog = null)
    {
        await using var ctx = CreateContext();
        var outcome = await PeopleKit.Reader(Db, ctx, catalog: catalog).GoingAsync(viewer, query);
        Assert.True(outcome.Ok, outcome.ErrorType);
        return outcome.Value!;
    }

    private async Task<List<Guid>> IdsAsync(Guid viewer, long city, string gender = SocialGenders.Male, bool underReview = false)
        => (await GoingAsync(PeopleKit.Viewer(viewer, gender: gender, underReview: underReview), Query(city))).Items.Select(i => i.UserId).ToList();

    [IntegrationFact]
    public async Task The_owner_and_the_joined_members_are_listed_and_nobody_else()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid owner, joined, invited, left;
        await using (var ctx = CreateContext())
        {
            owner = await PeopleKit.PersonAsync(ctx);
            joined = await PeopleKit.PersonAsync(ctx);
            invited = await PeopleKit.PersonAsync(ctx);
            left = await PeopleKit.PersonAsync(ctx);
            var trip = await PeopleKit.PlanAsync(ctx, owner, city);
            await BuddySeed.MembersAsync(ctx, trip, owner, [joined]);
            await BuddySeed.MembersAsync(ctx, trip, owner, [invited], TripMemberStatuses.Invited);
            await BuddySeed.MembersAsync(ctx, trip, owner, [left], TripMemberStatuses.Left);
            await PeopleKit.PlanAsync(ctx, await PeopleKit.PersonAsync(ctx), FeedKit.NewCity());
        }
        Assert.Equal(new[] { owner, joined }.Order(), (await IdsAsync(viewer, city)).Order());
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plan_whose_owner_is_no_active_seeker_feeds_nobody(bool roleChanged)
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid owner, joined;
        await using (var ctx = CreateContext())
        {
            owner = await PeopleKit.PersonAsync(ctx);
            joined = await PeopleKit.PersonAsync(ctx);
            var trip = await PeopleKit.PlanAsync(ctx, owner, city);
            await BuddySeed.MembersAsync(ctx, trip, owner, [joined]);
            var o = await ctx.Users.SingleAsync(u => u.Id == owner);
            if (roleChanged) o.RoleId = RentNearBy.Core.Models.UserRoles.StayOwnerId; else o.IsActive = false;
            await ctx.SaveChangesAsync();
        }
        Assert.Empty(await IdsAsync(viewer, city));
    }

    [IntegrationFact]
    public async Task One_card_per_person_with_the_dates_of_his_earliest_plan_and_no_trip_id_on_the_wire()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid owner;
        List<Guid> trips = [];
        await using (var ctx = CreateContext())
        {
            owner = await PeopleKit.PersonAsync(ctx);
            trips.Add(await PeopleKit.PlanAsync(ctx, owner, city, startInDays: 30, nights: 1));
            trips.Add(await PeopleKit.PlanAsync(ctx, owner, city, startInDays: 12, nights: 3));
            trips.Add(await PeopleKit.PlanAsync(ctx, owner, city, startInDays: 20, nights: 2));
        }
        var answer = await GoingAsync(PeopleKit.Viewer(viewer), Query(city));
        var card = Assert.Single(answer.Items);
        Assert.Equal(owner, card.UserId);
        Assert.Equal(OutingDateModes.WireExact, card.When.Mode);
        Assert.Equal((PeopleKit.Today.AddDays(12), PeopleKit.Today.AddDays(15)), (card.When.StartDate!.Value, card.When.EndDate!.Value));
        Assert.Null(answer.NextCursor);
        Assert.Equal(0, answer.LockedCount);

        var json = JsonSerializer.Serialize(answer, OutingModel.Wire);
        Assert.DoesNotContain("tripId", json, StringComparison.OrdinalIgnoreCase);
        foreach (var trip in trips)
        {
            Assert.DoesNotContain(trip.ToString(), json);
            Assert.DoesNotContain(trip.ToString("N"), json);
        }
        Assert.DoesNotContain("username", json);
    }

    [IntegrationFact]
    public async Task A_rough_plan_gives_its_window()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        await using (var ctx = CreateContext())
        {
            var owner = await PeopleKit.PersonAsync(ctx);
            ctx.Trips.Add(TripBuilder.RoughPlan(owner, 2, DateTime.UtcNow).With(t => t.CityKey = city).Build());
            await ctx.SaveChangesAsync();
        }
        var card = Assert.Single((await GoingAsync(PeopleKit.Viewer(viewer), Query(city))).Items);
        Assert.Equal(OutingDateModes.WireRough, card.When.Mode);
        Assert.Equal(2, card.When.Months);
        Assert.NotNull(card.When.WindowUntil);
    }

    [IntegrationFact]
    public async Task Friends_only_invite_only_events_and_dead_plans_never_feed_the_list()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        await using (var ctx = CreateContext())
        {
            var friendOwner = await PeopleKit.PersonAsync(ctx);
            await Support.Friends.FriendSeed.FriendsAsync(ctx, viewer, [friendOwner]);
            var friendsTrip = await PeopleKit.PlanAsync(ctx, friendOwner, city, visibility: OutingVisibilities.Friends);
            await BuddySeed.MembersAsync(ctx, friendsTrip, friendOwner, [await PeopleKit.PersonAsync(ctx)]);
            var inviteTrip = await PeopleKit.PlanAsync(ctx, await PeopleKit.PersonAsync(ctx), city, visibility: OutingVisibilities.InviteOnly);
            await BuddySeed.MembersAsync(ctx, inviteTrip, friendOwner, [await PeopleKit.PersonAsync(ctx)]);
            await FeedKit.EventAsync(ctx, await PeopleKit.PersonAsync(ctx), city);
            await PeopleKit.PlanAsync(ctx, await PeopleKit.PersonAsync(ctx), city, change: t => t.LockedAt = DateTime.UtcNow);
            await PeopleKit.PlanAsync(ctx, await PeopleKit.PersonAsync(ctx), city, change: t => t.HiddenByAdminAt = DateTime.UtcNow);
            await PeopleKit.PlanAsync(ctx, await PeopleKit.PersonAsync(ctx), city, change: t => t.EndsAt = DateTime.UtcNow.AddMinutes(-1));
            await PeopleKit.PlanAsync(ctx, await PeopleKit.PersonAsync(ctx), city, change: t =>
            {
                t.State = OutingStates.Completed;
                t.CompletedAt = DateTime.UtcNow;
            });
        }
        Assert.Empty(await IdsAsync(viewer, city));
    }

    [IntegrationFact]
    public async Task A_person_who_is_not_discoverable_is_never_listed_as_owner_or_as_member()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid goodOwner;
        await using (var ctx = CreateContext())
        {
            goodOwner = await PeopleKit.PersonAsync(ctx);
            var trip = await PeopleKit.PlanAsync(ctx, goodOwner, city, change: t => t.Seats = (short)OutingLimits.SeatsMax);
            var members = new List<Guid>();
            foreach (var (_, seed) in PeopleKit.Hidden)
            {
                members.Add(await seed(ctx, _ => { }));
                await PeopleKit.PlanAsync(ctx, await seed(ctx, _ => { }), city);
            }
            await BuddySeed.MembersAsync(ctx, trip, goodOwner, members);
            await PeopleKit.PlanAsync(ctx, viewer, city);
        }
        Assert.Equal([goodOwner], await IdsAsync(viewer, city));
    }

    [IntegrationFact]
    public async Task A_block_either_way_with_the_owner_or_with_any_member_removes_the_whole_outing_as_a_source()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid cleanOwner;
        await using (var ctx = CreateContext())
        {
            var iBlockedOwner = await PeopleKit.PersonAsync(ctx);
            var ownerBlockedMe = await PeopleKit.PersonAsync(ctx);
            var ownerOfMixed = await PeopleKit.PersonAsync(ctx);
            var memberBlockedMe = await PeopleKit.PersonAsync(ctx);
            var bystander = await PeopleKit.PersonAsync(ctx);
            cleanOwner = await PeopleKit.PersonAsync(ctx);

            var a = await PeopleKit.PlanAsync(ctx, iBlockedOwner, city);
            await BuddySeed.MembersAsync(ctx, a, iBlockedOwner, [await PeopleKit.PersonAsync(ctx)]);
            await PeopleKit.PlanAsync(ctx, ownerBlockedMe, city);
            var mixed = await PeopleKit.PlanAsync(ctx, ownerOfMixed, city);
            await BuddySeed.MembersAsync(ctx, mixed, ownerOfMixed, [memberBlockedMe, bystander]);
            await PeopleKit.PlanAsync(ctx, cleanOwner, city);

            await FeedKit.BlockAsync(ctx, viewer, iBlockedOwner);
            await FeedKit.BlockAsync(ctx, ownerBlockedMe, viewer);
            await FeedKit.BlockAsync(ctx, memberBlockedMe, viewer);
        }
        Assert.Equal([cleanOwner], await IdsAsync(viewer, city));
    }

    [IntegrationFact]
    public async Task A_blocked_member_seen_through_another_clean_outing_is_still_not_listed()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid blocked;
        await using (var ctx = CreateContext())
        {
            blocked = await PeopleKit.PersonAsync(ctx);
            await PeopleKit.PlanAsync(ctx, blocked, city);
            await FeedKit.BlockAsync(ctx, viewer, blocked);
        }
        Assert.DoesNotContain(blocked, await IdsAsync(viewer, city));
    }

    [IntegrationFact]
    public async Task People_of_a_women_only_plan_are_listed_only_for_a_woman_who_could_join()
    {
        var city = FeedKit.NewCity();
        var man = await ViewerAsync();
        var woman = await ViewerAsync(SocialGenders.Female);
        var other = await ViewerAsync(SocialGenders.Other);
        Guid owner, member;
        await using (var ctx = CreateContext())
        {
            owner = await PeopleKit.PersonAsync(ctx, SocialGenders.Female);
            member = await PeopleKit.PersonAsync(ctx, SocialGenders.Female);
            var trip = await PeopleKit.PlanAsync(ctx, owner, city, joinGender: JoinGenders.Women);
            await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        }
        Assert.Equal(new[] { owner, member }.Order(), (await IdsAsync(woman, city, SocialGenders.Female)).Order());
        Assert.Empty(await IdsAsync(man, city));
        Assert.Empty(await IdsAsync(other, city, SocialGenders.Other));
        Assert.Empty(await IdsAsync(woman, city, SocialGenders.Female, underReview: true));

        await using var read = CreateContext();
        var filtered = await PeopleKit.Reader(Db, read).GoingAsync(PeopleKit.Viewer(man), Query(city, gender: PeopleGenders.Female));
        Assert.Empty(filtered.Value!.Items);
        Assert.Equal(0, filtered.Value.LockedCount);
    }

    [IntegrationFact]
    public async Task People_of_a_men_only_plan_are_listed_only_for_a_man_who_could_join()
    {
        var city = FeedKit.NewCity();
        var man = await ViewerAsync();
        var woman = await ViewerAsync(SocialGenders.Female);
        Guid owner;
        await using (var ctx = CreateContext())
        {
            owner = await PeopleKit.PersonAsync(ctx);
            await PeopleKit.PlanAsync(ctx, owner, city, joinGender: JoinGenders.Men);
        }
        Assert.Equal([owner], await IdsAsync(man, city));
        Assert.Empty(await IdsAsync(woman, city, SocialGenders.Female));
        Assert.Empty(await IdsAsync(man, city, underReview: true));
    }

    [IntegrationFact]
    public async Task A_woman_of_a_women_only_plan_is_listed_for_a_man_through_her_open_plan()
    {
        var city = FeedKit.NewCity();
        var man = await ViewerAsync();
        Guid owner;
        await using (var ctx = CreateContext())
        {
            owner = await PeopleKit.PersonAsync(ctx, SocialGenders.Female);
            await PeopleKit.PlanAsync(ctx, owner, city, startInDays: 5, joinGender: JoinGenders.Women);
            await PeopleKit.PlanAsync(ctx, owner, city, startInDays: 40, nights: 1);
        }
        var card = Assert.Single((await GoingAsync(PeopleKit.Viewer(man), Query(city))).Items);
        Assert.Equal(owner, card.UserId);
        Assert.Equal(PeopleKit.Today.AddDays(40), card.When.StartDate);
    }

    [IntegrationFact]
    public async Task Switch_off_shows_two_people_a_capped_count_and_never_a_cursor()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        var all = new List<Guid>();
        await using (var ctx = CreateContext())
        {
            for (var i = 0; i < 12; i++)
            {
                var owner = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-i));
                all.Add(owner);
                await PeopleKit.PlanAsync(ctx, owner, city);
            }
        }
        var free = await GoingAsync(PeopleKit.Viewer(viewer, peopleSearch: false), Query(city));
        Assert.Equal(all.Take(OutingLimits.PeopleFreeVisible), free.Items.Select(i => i.UserId));
        Assert.Equal(OutingLimits.PeopleLockedShowMax, free.LockedCount);
        Assert.Null(free.NextCursor);

        var json = JsonSerializer.Serialize(free, OutingModel.Wire);
        foreach (var locked in all.Skip(OutingLimits.PeopleFreeVisible)) Assert.DoesNotContain(locked.ToString(), json);

        var open = await GoingAsync(PeopleKit.Viewer(viewer), Query(city));
        Assert.Equal(all, open.Items.Select(i => i.UserId));
        Assert.Equal(0, open.LockedCount);
    }

    [IntegrationTheory]
    [InlineData(1, 1, 0)]
    [InlineData(2, 2, 0)]
    [InlineData(3, 2, 1)]
    [InlineData(10, 2, 6)]
    public async Task The_free_count_is_the_real_rest_up_to_six(int people, int shown, int lockedCount)
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        await using (var ctx = CreateContext())
            for (var i = 0; i < people; i++)
                await PeopleKit.PlanAsync(ctx, await PeopleKit.PersonAsync(ctx), city);
        var free = await GoingAsync(PeopleKit.Viewer(viewer, peopleSearch: false), Query(city));
        Assert.Equal((shown, lockedCount), (free.Items.Count, free.LockedCount));
    }

    // Walks every page of an open viewer; one RankedListCache for the whole scroll.
    private async Task<List<Guid>> WalkAsync(PeopleViewer viewer, PeopleGoingQuery query, ITripCityCatalog? catalog = null)
    {
        var ranked = PeopleKit.Ranked(Db);
        var seen = new List<Guid>();
        string? cursor = null;
        var pages = 0;
        do
        {
            await using var ctx = CreateContext();
            var outcome = await PeopleKit.Reader(Db, ctx, catalog: catalog, ranked: ranked).GoingAsync(viewer, query with { Cursor = cursor });
            Assert.True(outcome.Ok, outcome.ErrorType);
            Assert.InRange(outcome.Value!.Items.Count, 1, 20);
            Assert.Equal(0, outcome.Value.LockedCount);
            seen.AddRange(outcome.Value.Items.Select(i => i.UserId));
            cursor = outcome.Value.NextCursor;
            pages++;
        } while (cursor is not null && pages < 20);
        return seen;
    }

    [IntegrationTheory]
    [InlineData(PeopleSorts.Active)]
    [InlineData(PeopleSorts.Distance)]
    public async Task Every_sort_pages_to_the_last_person_without_a_repeat_or_a_gap(string sort)
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        var home = new TripCityInfo { CityKey = FeedKit.NewCity(), Name = "Home", Latitude = 29.38, Longitude = 79.45 };
        var far = new TripCityInfo { CityKey = FeedKit.NewCity(), Name = "Far", Latitude = 32.24, Longitude = 77.19 };
        var people = new List<(Guid Id, DateOnly? Day, int Rank)>();
        await using (var ctx = CreateContext())
            for (var i = 0; i < 45; i++)
            {
                // Equal days cross the page edges; some people never were active; a third each at home, far and unknown.
                DateOnly? day = i % 5 == 0 ? null : PeopleKit.Today.AddDays(-(i % 2));
                var rank = i % 3;
                var owner = await PeopleKit.PersonAsync(ctx, profile: p =>
                {
                    p.LastActiveDate = day;
                    p.EventCityKey = rank == 0 ? home.CityKey : rank == 1 ? far.CityKey : null;
                });
                people.Add((owner, day, rank));
                await PeopleKit.PlanAsync(ctx, owner, city);
            }
        var activity = people.OrderByDescending(p => p.Day?.DayNumber ?? 0).ThenBy(p => p.Id, Comparer<Guid>.Create(TripExpenseEngine.CompareIds));
        var expected = (sort == PeopleSorts.Distance ? activity.OrderBy(p => p.Rank) : (IEnumerable<(Guid Id, DateOnly? Day, int Rank)>)activity)
            .Select(p => p.Id).ToList();

        var seen = await WalkAsync(PeopleKit.Viewer(viewer, eventCity: home.CityKey), Query(city, sort: sort), new FeedKit.Catalog(home, far));
        Assert.Equal(expected, seen);
    }

    [IntegrationFact]
    public async Task A_person_who_blocks_the_viewer_during_the_scroll_is_dropped_and_the_page_is_refilled()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        var all = new List<Guid>();
        await using (var ctx = CreateContext())
            for (var i = 0; i < 45; i++)
            {
                var owner = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-i));
                all.Add(owner);
                await PeopleKit.PlanAsync(ctx, owner, city);
            }
        var ranked = PeopleKit.Ranked(Db);
        await using var first = CreateContext();
        var page1 = (await PeopleKit.Reader(Db, first, ranked: ranked).GoingAsync(PeopleKit.Viewer(viewer), Query(city))).Value!;
        Assert.Equal(all.Take(20), page1.Items.Select(i => i.UserId));

        await using (var ctx = CreateContext())
            await FeedKit.BlockAsync(ctx, all[22], viewer);
        await using var second = Db.CreateCountingContext(out var counter);
        var page2 = (await PeopleKit.Reader(Db, second, ranked: ranked)
            .GoingAsync(PeopleKit.Viewer(viewer), Query(city) with { Cursor = page1.NextCursor })).Value!;
        Assert.Equal(all.Skip(20).Take(21).Where(id => id != all[22]), page2.Items.Select(i => i.UserId));
        Assert.Equal(2, counter.Count);
        Assert.NotNull(page2.NextCursor);
    }

    // The ranked list is a snapshot, the right to appear is not: what changes after page 1 is applied to page 2.
    [IntegrationTheory]
    [InlineData("private")]
    [InlineData("friends")]
    [InlineData("cancelled")]
    [InlineData("locked")]
    [InlineData("hidden")]
    [InlineData("left")]
    [InlineData("member block")]
    public async Task A_plan_that_stops_qualifying_during_the_scroll_takes_its_people_off_the_later_pages(string change)
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        var all = new List<Guid>();
        Guid trip = default, member = default, bystander = default;
        await using (var ctx = CreateContext())
        {
            for (var i = 0; i < 25; i++)
            {
                var owner = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-i));
                all.Add(owner);
                await PeopleKit.PlanAsync(ctx, owner, city);
            }
            member = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-100));
            bystander = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-101));
            var host = await PeopleKit.PersonAsync(ctx, profile: p => p.IsPrivate = true);
            trip = await PeopleKit.PlanAsync(ctx, host, city, change: t => t.Seats = 10);
            await BuddySeed.MembersAsync(ctx, trip, host, [member, bystander]);
        }
        var ranked = PeopleKit.Ranked(Db);
        await using var first = CreateContext();
        var page1 = (await PeopleKit.Reader(Db, first, ranked: ranked).GoingAsync(PeopleKit.Viewer(viewer), Query(city))).Value!;
        Assert.Equal(all.Take(20), page1.Items.Select(i => i.UserId));

        await using (var ctx = CreateContext())
        {
            var t = await ctx.Trips.SingleAsync(x => x.Id == trip);
            switch (change)
            {
                case "private": t.Visibility = OutingVisibilities.InviteOnly; break;
                case "friends": t.Visibility = OutingVisibilities.Friends; break;
                case "cancelled": t.EndsAt = DateTime.UtcNow.AddMinutes(-1); break;
                case "locked": t.LockedAt = DateTime.UtcNow; break;
                case "hidden": t.HiddenByAdminAt = DateTime.UtcNow; break;
                case "left":
                    await ctx.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == member)
                        .ExecuteUpdateAsync(x => x.SetProperty(m => m.Status, TripMemberStatuses.Left));
                    break;
                default: await FeedKit.BlockAsync(ctx, viewer, bystander); break;
            }
            await ctx.SaveChangesAsync();
        }
        await using var second = CreateContext();
        var page2 = (await PeopleKit.Reader(Db, second, ranked: ranked)
            .GoingAsync(PeopleKit.Viewer(viewer), Query(city) with { Cursor = page1.NextCursor })).Value!;
        var rest = all.Skip(20).ToList();
        if (change == "left") rest.Add(bystander);
        Assert.Equal(rest, page2.Items.Select(i => i.UserId));
        Assert.Null(page2.NextCursor);
    }

    [IntegrationFact]
    public async Task A_cursor_is_refused_for_a_locked_viewer_and_for_another_query_before_any_statement()
    {
        var viewer = await ViewerAsync();
        var city = FeedKit.NewCity();
        var other = KeysetCursor.SignList("going:other", 0, 0, Guid.NewGuid(), 2);
        await using var ctx = Db.CreateCountingContext(out var counter);
        var reader = PeopleKit.Reader(Db, ctx);

        var locked = await reader.GoingAsync(PeopleKit.Viewer(viewer, peopleSearch: false), Query(city) with { Cursor = other });
        Assert.Equal(SocialErrorTypes.PlusRequired, locked.ErrorType);
        Assert.Contains(PlusFeatures.PeopleSearch, JsonSerializer.Serialize(locked.ErrorData));

        var forged = await reader.GoingAsync(PeopleKit.Viewer(viewer), Query(city) with { Cursor = other });
        Assert.Equal(SocialErrorTypes.InvalidPlan, forged.ErrorType);
        Assert.Contains("cursor", JsonSerializer.Serialize(forged.ErrorData));
        Assert.Equal(0, counter.Count);
    }

    [IntegrationTheory]
    [InlineData(PeopleSorts.Distance, null, null, null, null)]
    [InlineData(PeopleSorts.Active, "today", null, null, null)]
    [InlineData(PeopleSorts.Active, null, "F", null, null)]
    [InlineData(PeopleSorts.Active, null, null, 21, null)]
    [InlineData(PeopleSorts.Active, null, null, null, 40)]
    public async Task An_advanced_member_with_the_switch_off_is_plus_required_before_any_statement(
        string sort, string? active, string? gender, int? ageMin, int? ageMax)
    {
        var viewer = await ViewerAsync();
        await using var ctx = Db.CreateCountingContext(out var counter);
        var outcome = await PeopleKit.Reader(Db, ctx).GoingAsync(PeopleKit.Viewer(viewer, peopleSearch: false, eventCity: 210000001),
            Query(FeedKit.NewCity(), sort: sort, active: active, gender: gender, ageMin: ageMin, ageMax: ageMax));
        Assert.Equal(SocialErrorTypes.PlusRequired, outcome.ErrorType);
        var data = JsonSerializer.Serialize(outcome.ErrorData);
        Assert.Contains(PlusFeatures.PeopleSearch, data);
        Assert.Contains("canUpgrade", data);
        Assert.Contains("planState", data);
        Assert.Null(outcome.Value);
        Assert.Equal(0, counter.Count);
    }

    [IntegrationFact]
    public async Task Dates_without_the_switch_are_free()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid inside;
        await using (var ctx = CreateContext())
        {
            inside = await PeopleKit.PersonAsync(ctx);
            await PeopleKit.PlanAsync(ctx, inside, city, startInDays: 10, nights: 2);
        }
        var free = await GoingAsync(PeopleKit.Viewer(viewer, peopleSearch: false),
            Query(city, PeopleKit.Today.AddDays(9), PeopleKit.Today.AddDays(11)));
        Assert.Equal([inside], free.Items.Select(i => i.UserId).ToArray());
    }

    [IntegrationFact]
    public async Task The_date_range_keeps_overlapping_exact_plans_and_rough_plans_that_reach_it()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid touchesStart, touchesEnd, before, after, rough, roughEnded;
        await using (var ctx = CreateContext())
        {
            touchesStart = await PeopleKit.PersonAsync(ctx);
            touchesEnd = await PeopleKit.PersonAsync(ctx);
            before = await PeopleKit.PersonAsync(ctx);
            after = await PeopleKit.PersonAsync(ctx);
            rough = await PeopleKit.PersonAsync(ctx);
            roughEnded = await PeopleKit.PersonAsync(ctx);
            await PeopleKit.PlanAsync(ctx, touchesStart, city, startInDays: 18, nights: 2);
            await PeopleKit.PlanAsync(ctx, touchesEnd, city, startInDays: 25, nights: 3);
            await PeopleKit.PlanAsync(ctx, before, city, startInDays: 16, nights: 3);
            await PeopleKit.PlanAsync(ctx, after, city, startInDays: 26, nights: 1);
            ctx.Trips.Add(TripBuilder.RoughPlan(rough, 2, DateTime.UtcNow).With(t => t.CityKey = city).Build());
            ctx.Trips.Add(TripBuilder.RoughPlan(roughEnded, 1, DateTime.UtcNow).With(t =>
            {
                t.CityKey = city;
                t.WindowUntil = PeopleKit.Today.AddDays(19);
                t.EndsAt = OutingClock.EndsAtRough(t.WindowUntil.Value);
            }).Build());
            await ctx.SaveChangesAsync();
        }
        var answer = await GoingAsync(PeopleKit.Viewer(viewer), Query(city, PeopleKit.Today.AddDays(20), PeopleKit.Today.AddDays(25)));
        Assert.Equal(new[] { touchesStart, touchesEnd, rough }.Order(), answer.Items.Select(i => i.UserId).Order());
    }

    [IntegrationFact]
    public async Task Filters_active_gender_and_age_narrow_the_list_and_its_count()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid womanToday, manToday, manWeek, manOld, young, senior;
        await using (var ctx = CreateContext())
        {
            womanToday = await PeopleKit.PersonAsync(ctx, SocialGenders.Female);
            manToday = await PeopleKit.PersonAsync(ctx);
            manWeek = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-6));
            manOld = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-20));
            young = await PeopleKit.PersonAsync(ctx, profile: p => p.BirthYear = (short)(PeopleKit.Today.Year - 20));
            senior = await PeopleKit.PersonAsync(ctx, profile: p => { p.BirthYear = (short)(PeopleKit.Today.Year - 61); p.LastActiveDate = null; });
            foreach (var owner in new[] { womanToday, manToday, manWeek, manOld, young, senior }) await PeopleKit.PlanAsync(ctx, owner, city);
        }
        async Task<Guid[]> With(PeopleGoingQuery q) => (await GoingAsync(PeopleKit.Viewer(viewer), q)).Items.Select(i => i.UserId).Order().ToArray();

        Assert.Equal(new[] { womanToday, manToday, young }.Order(), await With(Query(city, active: PeopleActiveFilters.Today)));
        Assert.Equal(new[] { womanToday, manToday, young, manWeek }.Order(), await With(Query(city, active: PeopleActiveFilters.Week)));
        Assert.Equal(new[] { womanToday, manToday, young, manWeek, manOld }.Order(), await With(Query(city, active: PeopleActiveFilters.Month)));
        Assert.Equal([womanToday], await With(Query(city, gender: PeopleGenders.Female)));
        Assert.Equal(new[] { manToday, manWeek, manOld, young, senior }.Order(), await With(Query(city, gender: PeopleGenders.Male)));
        Assert.Equal([young], await With(Query(city, ageMax: 25)));
        Assert.Equal([senior], await With(Query(city, ageMin: 60)));
        Assert.Equal(new[] { womanToday, manToday, manWeek, manOld }.Order(), await With(Query(city, ageMin: 26, ageMax: 59)));
    }

    [IntegrationFact]
    public async Task The_default_order_is_last_active_first_and_never_active_last()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        Guid today, week, never;
        await using (var ctx = CreateContext())
        {
            never = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = null);
            week = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-4));
            today = await PeopleKit.PersonAsync(ctx);
            foreach (var owner in new[] { never, week, today }) await PeopleKit.PlanAsync(ctx, owner, city);
        }
        Assert.Equal([today, week, never], await IdsAsync(viewer, city));
    }

    [IntegrationFact]
    public async Task Distance_orders_by_event_city_with_unknown_cities_last_and_sends_no_distance()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        var home = new TripCityInfo { CityKey = FeedKit.NewCity(), Name = "Home", Latitude = 29.38, Longitude = 79.45 };
        var near = new TripCityInfo { CityKey = FeedKit.NewCity(), Name = "Near", Latitude = 29.60, Longitude = 79.66 };
        var far = new TripCityInfo { CityKey = FeedKit.NewCity(), Name = "Far", Latitude = 32.24, Longitude = 77.19 };
        Guid atHome, atNear, atFar, noCity, offCatalog;
        await using (var ctx = CreateContext())
        {
            atFar = await PeopleKit.PersonAsync(ctx, profile: p => p.EventCityKey = far.CityKey);
            noCity = await PeopleKit.PersonAsync(ctx);
            atNear = await PeopleKit.PersonAsync(ctx, profile: p => { p.EventCityKey = near.CityKey; p.LastActiveDate = PeopleKit.Today.AddDays(-5); });
            offCatalog = await PeopleKit.PersonAsync(ctx, profile: p => { p.EventCityKey = FeedKit.NewCity(); p.LastActiveDate = PeopleKit.Today.AddDays(-9); });
            atHome = await PeopleKit.PersonAsync(ctx, profile: p => { p.EventCityKey = home.CityKey; p.LastActiveDate = null; });
            foreach (var owner in new[] { atFar, noCity, atNear, offCatalog, atHome }) await PeopleKit.PlanAsync(ctx, owner, city);
        }
        var answer = await GoingAsync(PeopleKit.Viewer(viewer, eventCity: home.CityKey), Query(city, sort: PeopleSorts.Distance),
            new FeedKit.Catalog(home, near, far));
        Assert.Equal([atHome, atNear, atFar, noCity, offCatalog], answer.Items.Select(i => i.UserId).ToArray());

        var json = JsonSerializer.Serialize(answer, OutingModel.Wire);
        Assert.DoesNotContain("km", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("distance", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("eventCity", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(far.CityKey.ToString(), json);
    }

    [IntegrationFact]
    public async Task Distance_without_a_viewer_event_city_names_sort_and_a_dead_catalog_is_unavailable()
    {
        var viewer = await ViewerAsync();
        await using var ctx = Db.CreateCountingContext(out var counter);
        var noCity = await PeopleKit.Reader(Db, ctx).GoingAsync(PeopleKit.Viewer(viewer), Query(FeedKit.NewCity(), sort: PeopleSorts.Distance));
        Assert.Equal(SocialErrorTypes.InvalidPlan, noCity.ErrorType);
        Assert.Contains("sort", JsonSerializer.Serialize(noCity.ErrorData));

        var offCatalog = await PeopleKit.Reader(Db, ctx).GoingAsync(PeopleKit.Viewer(viewer, eventCity: 12345),
            Query(FeedKit.NewCity(), sort: PeopleSorts.Distance));
        Assert.Equal(SocialErrorTypes.InvalidPlan, offCatalog.ErrorType);

        var down = await PeopleKit.Reader(Db, ctx, catalog: new Support.Social.FakeCityCatalog()).GoingAsync(
            PeopleKit.Viewer(viewer, eventCity: 210000001), Query(FeedKit.NewCity(), sort: PeopleSorts.Distance));
        Assert.Equal(SocialErrorTypes.CityCatalogUnavailable, down.ErrorType);
        Assert.Equal(0, counter.Count);
    }

    [IntegrationFact]
    public async Task A_page_is_one_statement_on_the_request_whatever_the_number_of_people()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        await using (var seed = CreateContext())
        {
            for (var i = 0; i < 6; i++)
            {
                var owner = await PeopleKit.PersonAsync(seed);
                var trip = await PeopleKit.PlanAsync(seed, owner, city, change: t => t.Seats = (short)OutingLimits.SeatsMax);
                await BuddySeed.MembersAsync(seed, trip, owner, await PeopleKit.PeopleAsync(seed, 4));
            }
        }
        await using var ctx = Db.CreateCountingContext(out var counter);
        var outcome = await PeopleKit.Reader(Db, ctx).GoingAsync(PeopleKit.Viewer(viewer), Query(city));
        Assert.Equal(20, outcome.Value!.Items.Count);
        Assert.NotNull(outcome.Value.NextCursor);
        Assert.Equal(1, counter.Count);
    }

    [IntegrationFact]
    public async Task Everybody_is_reachable_past_forty_plans_while_a_locked_viewer_stays_bounded()
    {
        var city = FeedKit.NewCity();
        var viewer = await ViewerAsync();
        var owners = new List<Guid>();
        await using (var seed = CreateContext())
        {
            for (var i = 0; i < OutingLimits.PeopleGoingSourceOutings + 2; i++)
            {
                var owner = await PeopleKit.PersonAsync(seed);
                owners.Add(owner);
                var trip = await PeopleKit.PlanAsync(seed, owner, city, startInDays: 5 + i, nights: 1, change: t => t.Seats = (short)OutingLimits.SeatsMax);
                if (i < 15) await BuddySeed.MembersAsync(seed, trip, owner, await PeopleKit.PeopleAsync(seed, 2));
            }
        }
        var seen = await WalkAsync(PeopleKit.Viewer(viewer), Query(city));
        Assert.Equal(72, seen.Count);
        Assert.Equal(72, seen.Distinct().Count());
        Assert.All(owners, o => Assert.Contains(o, seen));

        var free = await GoingAsync(PeopleKit.Viewer(viewer, peopleSearch: false), Query(city));
        Assert.Equal(OutingLimits.PeopleFreeVisible, free.Items.Count);
        Assert.Equal(OutingLimits.PeopleLockedShowMax, free.LockedCount);
    }
}
