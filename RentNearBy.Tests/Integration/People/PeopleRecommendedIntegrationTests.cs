using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;

namespace RentNearBy.Tests.Integration.People;

// Recommended Travellers on a real database. The pools are preloaded in a memory store (the shared test database holds other
// tests' people), so every list is exact. Needs RENTNEARBY_TEST_DB.
public class PeopleRecommendedIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> ViewerAsync(string? state = null, string? city = null)
    {
        await using var ctx = CreateContext();
        return await PeopleKit.PersonAsync(ctx, profile: p => { p.HomeStateName = state; p.HomeCityName = city; });
    }

    // The pool of everywhere = the given ids; the viewer has no home state unless one is named.
    private async Task<List<Guid>> RecommendedAsync(Guid viewer, IEnumerable<Guid> pool, string? state = null, string? city = null)
    {
        var pools = new List<(string, IEnumerable<Guid>)> { (OutingFeedKeys.PeoplePoolAll, pool) };
        if (state is not null) pools.Add((PeopleKit.StateKey(state), pool));
        await using var ctx = CreateContext();
        var catalog = state is null ? null : PeopleKit.CatalogOf(state);
        var cards = await PeopleKit.Reader(Db, ctx, PeopleKit.StoreWith(pools.ToArray()), catalog).RecommendedAsync(PeopleKit.Viewer(viewer, state: state, city: city));
        return cards.Select(c => c.UserId).ToList();
    }

    [IntegrationTheory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(10, 5)]
    [InlineData(14, 5)]
    public async Task One_person_is_already_shown_and_five_is_the_most(int people, int shown)
    {
        var viewer = await ViewerAsync();
        List<Guid> pool;
        await using (var ctx = CreateContext())
            pool = await PeopleKit.PeopleAsync(ctx, people);
        Assert.Equal(shown, (await RecommendedAsync(viewer, pool)).Count);
    }

    [IntegrationFact]
    public async Task Three_good_people_beside_hidden_ones_are_the_only_ones_shown()
    {
        var viewer = await ViewerAsync();
        var pool = new List<Guid> { viewer };
        List<Guid> good;
        await using (var ctx = CreateContext())
        {
            good = await PeopleKit.PeopleAsync(ctx, 3);
            pool.AddRange(good);
            foreach (var (_, seed) in PeopleKit.Hidden) pool.Add(await seed(ctx, _ => { }));
        }
        Assert.Equal(good.Order(), (await RecommendedAsync(viewer, pool)).Order());
    }

    [IntegrationFact]
    public async Task Nobody_who_is_not_discoverable_is_recommended_and_never_the_viewer()
    {
        var viewer = await ViewerAsync();
        var pool = new List<Guid> { viewer };
        List<Guid> good;
        await using (var ctx = CreateContext())
        {
            good = await PeopleKit.PeopleAsync(ctx, 5);
            pool.AddRange(good);
            foreach (var (_, seed) in PeopleKit.Hidden) pool.Add(await seed(ctx, _ => { }));
            var iBlocked = await PeopleKit.PersonAsync(ctx);
            var blockedMe = await PeopleKit.PersonAsync(ctx);
            await FeedKit.BlockAsync(ctx, viewer, iBlocked);
            await FeedKit.BlockAsync(ctx, blockedMe, viewer);
            pool.AddRange([iBlocked, blockedMe]);
        }
        Assert.Equal(good.Order(), (await RecommendedAsync(viewer, pool)).Order());
    }

    [IntegrationFact]
    public async Task Friends_and_waiting_requests_either_way_are_left_out()
    {
        var viewer = await ViewerAsync();
        List<Guid> good;
        var pool = new List<Guid>();
        await using (var ctx = CreateContext())
        {
            good = await PeopleKit.PeopleAsync(ctx, 4);
            var friend = await PeopleKit.PersonAsync(ctx);
            var iAsked = await PeopleKit.PersonAsync(ctx);
            var askedMe = await PeopleKit.PersonAsync(ctx);
            var declinedMeSilently = await PeopleKit.PersonAsync(ctx);
            var expired = await PeopleKit.PersonAsync(ctx);
            await FriendSeed.FriendsAsync(ctx, viewer, [friend]);
            await FriendSeed.RequestsAsync(ctx, viewer, [iAsked]);
            await FriendSeed.RequestsAsync(ctx, askedMe, [viewer]);
            await FriendSeed.RequestsAsync(ctx, viewer, [declinedMeSilently], FriendRequestStatuses.Declined);
            var old = await FriendSeed.RequestsAsync(ctx, viewer, [expired], FriendRequestStatuses.Declined, TimeSpan.FromDays(60));
            await ctx.Set<RentNearBy.Core.Entities.Friends.FriendRequest>().Where(r => old.Contains(r.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAt, DateTime.UtcNow.AddDays(-1)));
            good.Add(expired);
            pool.AddRange(good);
            pool.AddRange([friend, iAsked, askedMe, declinedMeSilently]);
        }
        Assert.Equal(good.Order(), (await RecommendedAsync(viewer, pool)).Order());
    }

    [IntegrationFact]
    public async Task A_person_blocked_or_befriended_after_the_pool_was_cached_is_dropped_at_the_next_read()
    {
        var viewer = await ViewerAsync();
        List<Guid> pool;
        await using (var ctx = CreateContext())
            pool = await PeopleKit.PeopleAsync(ctx, 7);
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, pool));

        await using (var first = CreateContext())
            Assert.Equal(7, (await PeopleKit.Reader(Db, first, store).RecommendedAsync(PeopleKit.Viewer(viewer))).Count);

        await using (var change = CreateContext())
        {
            await FeedKit.BlockAsync(change, pool[0], viewer);
            await FriendSeed.FriendsAsync(change, viewer, [pool[1]]);
            await change.Set<UserProfile>().Where(p => p.UserId == pool[2]).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsPrivate, true));
        }
        await using var second = CreateContext();
        var cards = await PeopleKit.Reader(Db, second, store).RecommendedAsync(PeopleKit.Viewer(viewer));
        Assert.Equal(pool.Skip(3).Order(), cards.Select(c => c.UserId).Order());
    }

    [IntegrationFact]
    public async Task The_order_is_mutual_friends_then_my_outings_then_home_city_then_state_then_the_rest()
    {
        var state = PeopleKit.NewState();
        var viewer = await ViewerAsync(state, "Almora");
        Guid mutual, outing, sameCity, sameState, rest, cityOfAnotherState;
        await using (var ctx = CreateContext())
        {
            rest = await PeopleKit.PersonAsync(ctx);
            cityOfAnotherState = await PeopleKit.PersonAsync(ctx, profile: p => { p.HomeCityName = "Almora"; p.HomeStateName = PeopleKit.NewState(); p.LastActiveDate = PeopleKit.Today.AddDays(-1); });
            sameState = await PeopleKit.PersonAsync(ctx, profile: p => { p.HomeStateName = state; p.HomeCityName = "Ranikhet"; });
            sameCity = await PeopleKit.PersonAsync(ctx, profile: p => { p.HomeStateName = state; p.HomeCityName = "Almora"; });
            outing = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-9));
            mutual = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = null);

            var between = await PeopleKit.PersonAsync(ctx);
            await FriendSeed.FriendsAsync(ctx, viewer, [between]);
            await FriendSeed.FriendsAsync(ctx, between, [mutual]);
            var trip = await PeopleKit.PlanAsync(ctx, viewer, FeedKit.NewCity(), visibility: OutingVisibilities.InviteOnly);
            await BuddySeed.MembersAsync(ctx, trip, viewer, [outing]);
        }
        var ids = await RecommendedAsync(viewer, [rest, cityOfAnotherState, sameState, sameCity], state, "Almora");
        Assert.Equal([mutual, outing, sameCity, sameState, rest, cityOfAnotherState], ids);
    }

    [IntegrationFact]
    public async Task People_of_an_outing_i_joined_and_its_owner_are_candidates_and_an_ended_outing_is_not()
    {
        var viewer = await ViewerAsync();
        Guid owner, coMember, endedOwner;
        List<Guid> pool;
        await using (var ctx = CreateContext())
        {
            pool = await PeopleKit.PeopleAsync(ctx, 4);
            owner = await PeopleKit.PersonAsync(ctx);
            coMember = await PeopleKit.PersonAsync(ctx);
            endedOwner = await PeopleKit.PersonAsync(ctx);
            var trip = await PeopleKit.PlanAsync(ctx, owner, FeedKit.NewCity());
            await BuddySeed.MembersAsync(ctx, trip, owner, [viewer, coMember]);
            var ended = await PeopleKit.PlanAsync(ctx, endedOwner, FeedKit.NewCity(), change: t => t.EndsAt = DateTime.UtcNow.AddMinutes(-1));
            await BuddySeed.MembersAsync(ctx, ended, endedOwner, [viewer]);
        }
        var ids = await RecommendedAsync(viewer, pool);
        Assert.Equal(new[] { owner, coMember }.Order(), ids.Take(2).Order());
        Assert.DoesNotContain(endedOwner, ids);
        Assert.Equal(6, ids.Count);
    }

    [IntegrationFact]
    public async Task Inside_a_tier_activity_then_a_photo_then_a_hash_of_viewer_and_person_decide()
    {
        var viewer = await ViewerAsync();
        Guid activeToday, withPhoto;
        List<Guid> ties;
        await using (var ctx = CreateContext())
        {
            ties = await PeopleKit.PeopleAsync(ctx, 4, p => p.LastActiveDate = PeopleKit.Today.AddDays(-2));
            withPhoto = await PeopleKit.PersonAsync(ctx, profile: p => p.LastActiveDate = PeopleKit.Today.AddDays(-2),
                user: u => u.ProfilePhotoUrl = "https://res.cloudinary.com/demo/image/upload/v1/people/b.jpg");
            activeToday = await PeopleKit.PersonAsync(ctx);
        }
        string Hash(Guid id) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(viewer.ToString() + id))).ToLowerInvariant();
        var expected = new List<Guid> { activeToday, withPhoto };
        expected.AddRange(ties.OrderBy(Hash, StringComparer.Ordinal));

        var pool = ties.Append(withPhoto).Append(activeToday).ToList();
        var first = await RecommendedAsync(viewer, pool);
        Assert.Equal(expected, first);
        pool.Reverse();
        Assert.Equal(first, await RecommendedAsync(viewer, pool));
    }

    [IntegrationFact]
    public async Task The_state_pool_is_loaded_once_from_the_index_order_and_then_served_from_the_store()
    {
        var state = PeopleKit.NewState();
        var viewer = await ViewerAsync(state);
        List<Guid> inState;
        await using (var ctx = CreateContext())
        {
            inState = await PeopleKit.PeopleAsync(ctx, 5, p => p.HomeStateName = state);
            await PeopleKit.PersonAsync(ctx, profile: p => { p.HomeStateName = state; p.LastActiveDate = null; });
            await PeopleKit.PersonAsync(ctx, profile: p => { p.HomeStateName = state; p.IsPrivate = true; });
        }
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, []));
        var poolCounter = new QueryCounter();
        ApplicationDbContext PoolContext() => new(QueryCounterExtensions.CountingOptions(Db.ConnectionString!, poolCounter));

        await using (var cold = Db.CreateCountingContext(out var coldCounter))
        {
            var cards = await PeopleKit.Reader(Db, cold, store, PeopleKit.CatalogOf(state), poolContext: PoolContext).RecommendedAsync(PeopleKit.Viewer(viewer, state: state));
            Assert.Equal(inState.Order(), cards.Select(c => c.UserId).Order());
            Assert.Equal(1, coldCounter.Count);
            Assert.Equal(1, poolCounter.Count);
        }
        var cached = FeedIdPage.Parse(store.Values[PeopleKit.StateKey(state)])!;
        Assert.Equal(inState.Append(viewer).Order(), cached.Ids.Order());
        Assert.Null(cached.NextCursor);

        poolCounter.Reset();
        await using var warm = Db.CreateCountingContext(out var warmCounter);
        var again = await PeopleKit.Reader(Db, warm, store, PeopleKit.CatalogOf(state), poolContext: PoolContext).RecommendedAsync(PeopleKit.Viewer(viewer, state: state));
        Assert.Equal(5, again.Count);
        Assert.Equal(1, warmCounter.Count);
        Assert.Equal(0, poolCounter.Count);
    }

    [IntegrationFact]
    public async Task A_state_with_one_person_still_reads_the_pool_of_everywhere_too()
    {
        var state = PeopleKit.NewState();
        var viewer = await ViewerAsync(state);
        List<Guid> everywhere, local;
        await using (var ctx = CreateContext())
        {
            local = await PeopleKit.PeopleAsync(ctx, 1, p => p.HomeStateName = state);
            everywhere = await PeopleKit.PeopleAsync(ctx, 6);
        }
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, everywhere));
        await using var read = CreateContext();
        var cards = await PeopleKit.Reader(Db, read, store, PeopleKit.CatalogOf(state)).RecommendedAsync(PeopleKit.Viewer(viewer, state: state));
        Assert.Equal(everywhere.Concat(local).Order(), cards.Select(c => c.UserId).Order());
        Assert.Equal(local[0], cards[0].UserId);
    }

    [IntegrationFact]
    public async Task A_home_state_the_catalog_does_not_know_reads_only_the_pool_of_everywhere()
    {
        var state = PeopleKit.NewState();
        var viewer = await ViewerAsync(state);
        List<Guid> everywhere;
        await using (var ctx = CreateContext())
        {
            await PeopleKit.PeopleAsync(ctx, 5, p => p.HomeStateName = state);
            everywhere = await PeopleKit.PeopleAsync(ctx, 4);
        }
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, everywhere));
        await using var read = CreateContext();
        var cards = await PeopleKit.Reader(Db, read, store, PeopleKit.CatalogOf(PeopleKit.NewState())).RecommendedAsync(PeopleKit.Viewer(viewer, state: state));
        Assert.Equal(everywhere.Order(), cards.Select(c => c.UserId).Order());
        Assert.DoesNotContain(store.Values.Keys, k => k.StartsWith("pp:s:", StringComparison.Ordinal));
    }

    [IntegrationFact]
    public async Task Two_spellings_of_one_known_state_share_one_key_and_read_the_catalog_spelling()
    {
        var state = PeopleKit.NewState();
        var viewer = await ViewerAsync(state.ToUpperInvariant());
        List<Guid> inState;
        await using (var ctx = CreateContext())
            inState = await PeopleKit.PeopleAsync(ctx, 5, p => p.HomeStateName = state);
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, []));
        await using (var read = CreateContext())
        {
            var cards = await PeopleKit.Reader(Db, read, store, PeopleKit.CatalogOf(state)).RecommendedAsync(PeopleKit.Viewer(viewer, state: "  " + state.ToUpperInvariant()));
            Assert.Equal(inState.Order(), cards.Select(c => c.UserId).Order());
        }
        Assert.Equal(PeopleKit.StateKey(state), PeopleKit.StateKey(state.ToUpperInvariant()));
        Assert.Single(store.Values.Keys, k => k.StartsWith("pp:s:", StringComparison.Ordinal) && !k.EndsWith(":stale", StringComparison.Ordinal) && !k.EndsWith(":lock", StringComparison.Ordinal));
        Assert.True(store.Values.ContainsKey(PeopleKit.StateKey(state)));
    }

    [IntegrationFact]
    public async Task A_state_name_never_reaches_a_cache_key_as_typed()
    {
        Assert.Equal("pp:s:uttarakhand", PeopleKit.StateKey("Uttarakhand"));
        Assert.Equal("pp:s:himachal_pradesh", PeopleKit.StateKey("Himachal Pradesh"));
        var odd = PeopleKit.StateKey("x:*\n{evil}");
        Assert.Matches("^pp:s:[a-z0-9_]*$", odd);

        var viewer = await ViewerAsync();
        List<Guid> everywhere;
        await using (var ctx = CreateContext())
            everywhere = await PeopleKit.PeopleAsync(ctx, 4);
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, everywhere));
        await using var read = CreateContext();
        var cards = await PeopleKit.Reader(Db, read, store).RecommendedAsync(PeopleKit.Viewer(viewer, state: "   "));
        Assert.Equal(4, cards.Count);
        Assert.DoesNotContain(store.Values.Keys, k => k.StartsWith("pp:s:", StringComparison.Ordinal));
    }

    [IntegrationFact]
    public async Task Cards_carry_the_portrait_thumb_and_the_plus_badge_only_while_payment_is_on()
    {
        var viewer = await ViewerAsync();
        List<Guid> pool;
        await using (var ctx = CreateContext())
        {
            pool = await PeopleKit.PeopleAsync(ctx, 3);
            pool.Add(await PeopleKit.PersonAsync(ctx, user: u => u.ProfilePhotoUrl = "https://res.cloudinary.com/demo/image/upload/v1/people/c.jpg"));
        }
        var store = PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, pool));
        await using var read = CreateContext();
        var cards = await PeopleKit.Reader(Db, read, store, paymentOn: false).RecommendedAsync(PeopleKit.Viewer(viewer));
        Assert.Equal(4, cards.Count);
        Assert.All(cards, c => Assert.False(c.Plus));
        Assert.All(cards, c => Assert.Null(c.Username));
        Assert.Contains(cards, c => c.CardPhotoUrl is not null && c.CardPhotoUrl.Contains("w_360,h_504"));
        Assert.Equal(3, cards.Count(c => c.CardPhotoUrl is null));
    }

    [IntegrationFact]
    public async Task Friends_of_friends_are_capped_before_the_profile_join()
    {
        var viewer = await ViewerAsync();
        List<Guid> seconds;
        await using (var ctx = CreateContext())
        {
            var firsts = await PeopleKit.PeopleAsync(ctx, 3);
            await FriendSeed.FriendsAsync(ctx, viewer, firsts);
            seconds = await PeopleKit.PeopleAsync(ctx, 12);
            foreach (var f in firsts) await FriendSeed.FriendsAsync(ctx, f, seconds);
        }
        await using var read = Db.CreateCountingContext(out var counter);
        var cards = await PeopleKit.Reader(Db, read, PeopleKit.StoreWith((OutingFeedKeys.PeoplePoolAll, []))).RecommendedAsync(PeopleKit.Viewer(viewer));
        Assert.Equal(OutingLimits.RailMax, cards.Count);
        Assert.All(cards, c => Assert.Contains(c.UserId, seconds));
        Assert.Equal(1, counter.Count);
        Assert.Equal(500, OutingLimits.RecommendedCandidatesMax);
    }
}
