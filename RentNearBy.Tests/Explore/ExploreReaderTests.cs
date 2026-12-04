using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Tests.Explore.ExploreKit;

namespace RentNearBy.Tests.Explore;

// GET /trips/explore, /trips/destinations and /trips/happening composed by ExploreReader (EXPLORE_ARCH 4.3, 4.4, 4.6, Z3,
// Z5, Z13, Z25, Z28): sections independent, [] when empty, rails in list order, one overlay for both rails, budgets of 11.
public class ExploreReaderTests
{
    private static readonly Guid DistrictA = Guid.NewGuid();
    private static readonly Guid DistrictB = Guid.NewGuid();
    private const long OwnCity = 210000100;
    private const long SameDistrictCity = 210000101;
    private const long OtherCity = 210000200;
    private const long NoDistrictCity = 210000300;

    private static ExploreKit Kit()
    {
        var kit = new ExploreKit { EventCity = OwnCity, OwnDistrict = DistrictA };
        kit.Districts.ByCity[OwnCity] = Found(DistrictA, "Nainital", OwnCity);
        kit.Districts.ByCity[SameDistrictCity] = Found(DistrictA, "Nainital", SameDistrictCity);
        kit.Districts.ByCity[OtherCity] = Found(DistrictB, "Dehradun", OtherCity);
        kit.Districts.ByCity[NoDistrictCity] = new DistrictAnswer(DistrictLookup.NoDistrict, null, NoDistrictCity);
        return kit;
    }

    private static List<Guid> Rail(ExploreKit kit, string sort, int n, string kind = OutingKinds.Plan)
    {
        var ids = Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids) kit.Feed.Cards[id] = Card(id, kind);
        kit.Feed.Rails[sort].AddRange(ids);
        return ids;
    }

    // ------------------------------------------------------------------ explore home

    [Fact]
    public async Task Every_section_empty_is_five_empty_lists()
    {
        var kit = Kit();
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Empty(home.Travellers);
        Assert.Empty(home.Trending);
        Assert.Empty(home.Upcoming);
        Assert.Empty(home.LatestEvents);
        Assert.Empty(home.Destinations);
        Assert.NotNull(home.Travellers);
        Assert.NotNull(home.Destinations);
    }

    [Fact]
    public async Task Each_section_is_independent_one_empty_never_hides_another()
    {
        var kit = Kit();
        Rail(kit, FeedSorts.Start, 3);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Empty(home.Trending);
        Assert.Equal(3, home.Upcoming.Count);
        Assert.Empty(home.Travellers);
        Assert.Empty(home.Destinations);
    }

    [Fact]
    public async Task Trending_and_upcoming_keep_the_list_order()
    {
        var kit = Kit();
        var trending = Rail(kit, FeedSorts.Popular, 5);
        var upcoming = Rail(kit, FeedSorts.Start, 6);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal(trending, home.Trending.Select(c => c.TripId));
        Assert.Equal(upcoming, home.Upcoming.Select(c => c.TripId));
    }

    [Fact]
    public async Task Rails_take_at_most_rail_max_ids_of_the_shared_first_pages()
    {
        var kit = Kit();
        Rail(kit, FeedSorts.Popular, OutingLimits.RailMax + 5);
        Rail(kit, FeedSorts.Start, OutingLimits.RailMax + 5);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal(OutingLimits.RailMax, home.Trending.Count);
        Assert.Equal(OutingLimits.RailMax, home.Upcoming.Count);
    }

    [Fact]
    public async Task Both_rails_cost_one_overlay_call_over_the_union_of_ids()
    {
        var kit = Kit();
        var trending = Rail(kit, FeedSorts.Popular, 4);
        var upcoming = Rail(kit, FeedSorts.Start, 4);
        kit.Feed.Rails[FeedSorts.Start].Insert(0, trending[0]);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;

        Assert.Single(kit.Feed.OverlayIds);
        Assert.Equal(8, kit.Feed.OverlayIds[0].Count);
        Assert.Equal(kit.Feed.OverlayIds[0].Distinct().Count(), kit.Feed.OverlayIds[0].Count);
        Assert.Equal(trending[0], home.Upcoming[0].TripId);
        Assert.Equal(trending[0], home.Trending[0].TripId);
        Assert.Equal(5, home.Upcoming.Count);
        Assert.Equal(upcoming, home.Upcoming.Skip(1).Select(c => c.TripId));
    }

    private static List<Guid> Latest(ExploreKit kit, int n)
    {
        var ids = Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids) kit.Feed.Cards[id] = Card(id, OutingKinds.Event);
        kit.Feed.Latest.AddRange(ids);
        return ids;
    }

    [Fact]
    public async Task Latest_events_are_the_first_five_the_viewer_may_see_in_page_order()
    {
        var kit = Kit();
        var latest = Latest(kit, 9);
        kit.Feed.HiddenForViewer.Add(latest[0]);
        kit.Feed.HiddenForViewer.Add(latest[2]);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal([latest[1], latest[3], latest[4], latest[5], latest[6]], home.LatestEvents.Select(c => c.TripId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Latest_events_need_no_event_city_and_no_travel_mode(bool travelMode)
    {
        var kit = Kit();
        kit.EventCity = null;
        kit.Limits = LimitsOf(travelMode: travelMode);
        var latest = Latest(kit, 3);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal(latest, home.LatestEvents.Select(c => c.TripId));
    }

    [Fact]
    public async Task An_event_may_be_latest_and_upcoming_with_one_overlay_over_the_union()
    {
        var kit = Kit();
        var upcoming = Rail(kit, FeedSorts.Start, 3, OutingKinds.Event);
        var latest = Latest(kit, 2);
        kit.Feed.Latest.Add(upcoming[1]);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;

        Assert.Equal(upcoming, home.Upcoming.Select(c => c.TripId));
        Assert.Equal([latest[0], latest[1], upcoming[1]], home.LatestEvents.Select(c => c.TripId));
        Assert.Single(kit.Feed.OverlayIds);
        Assert.Equal(5, kit.Feed.OverlayIds[0].Count);
    }

    [Fact]
    public async Task A_card_the_overlay_drops_is_absent_and_the_order_of_the_rest_holds()
    {
        var kit = Kit();
        var trending = Rail(kit, FeedSorts.Popular, 4);
        kit.Feed.HiddenForViewer.Add(trending[1]);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal([trending[0], trending[2], trending[3]], home.Trending.Select(c => c.TripId));
    }

    [Fact]
    public async Task Without_travel_mode_the_rails_carry_the_events_of_the_own_event_city_only()
    {
        var kit = Kit();
        await kit.Reader().HomeAsync(kit.Me);
        Assert.All(kit.Feed.ScopesSeen, s => Assert.Equal(EventScope.City(OwnCity), s));
    }

    [Fact]
    public async Task With_travel_mode_the_rails_carry_every_event()
    {
        var kit = Kit();
        kit.Limits = LimitsOf(travelMode: true);
        await kit.Reader().HomeAsync(kit.Me);
        Assert.All(kit.Feed.ScopesSeen, s => Assert.Equal(EventScope.All, s));
    }

    [Fact]
    public async Task Without_an_event_city_and_travel_mode_the_rails_carry_plans_only()
    {
        var kit = Kit();
        kit.EventCity = null;
        await kit.Reader().HomeAsync(kit.Me);
        Assert.All(kit.Feed.ScopesSeen, s => Assert.Equal(EventScope.None, s));
    }

    [Fact]
    public async Task Travellers_come_from_the_people_reader_with_the_viewer_of_the_head_row()
    {
        var kit = Kit();
        kit.People.Recommended = [Person("Asha"), Person("Ravi"), Person("Neha"), Person("Kabir")];
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal(4, home.Travellers.Count);
        Assert.Equal(kit.Me, kit.People.LastViewer!.UserId);
        Assert.Equal(OwnCity, kit.People.LastViewer.EventCityKey);
        Assert.Equal("Uttarakhand", kit.People.LastViewer.HomeStateName);
    }

    [Fact]
    public async Task One_traveller_is_shown_and_nobody_is_an_empty_list()
    {
        var kit = Kit();
        kit.People.Recommended = [Person("Asha")];
        Assert.Single((await kit.Reader().HomeAsync(kit.Me)).Value!.Travellers);
        var empty = Kit();
        empty.People.Recommended = [];
        Assert.Empty((await empty.Reader().HomeAsync(empty.Me)).Value!.Travellers);
    }

    [Fact]
    public async Task Explore_destinations_are_the_top_ten_minus_the_viewers_own_plans()
    {
        var kit = Kit();
        kit.Counts.Top = Enumerable.Range(1, 15).Select(i => City(210000000 + i, "C" + i.ToString("00"), 100 - i)).ToList();
        kit.Counts.Own = new() { [210000001] = 99 };
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.Equal(OutingLimits.RailMax, home.Destinations.Count);
        Assert.DoesNotContain(home.Destinations, d => d.CityKey == 210000001);
        Assert.All(home.Destinations, d => Assert.True(d.ActivePlans >= 1));
    }

    [Fact]
    public async Task No_user_row_is_the_no_user_outcome_and_nothing_else_is_read()
    {
        var kit = Kit();
        kit.NoUser = true;
        var outcome = await kit.Reader().HomeAsync(kit.Me);
        Assert.Equal(ExploreReader.NoUser, outcome.ErrorType);
        Assert.Equal(1, kit.Statements);
        Assert.Empty(kit.Feed.ScopesSeen);
    }

    [Fact]
    public async Task Explore_budget_is_four_statements_whatever_the_number_of_cards()
    {
        foreach (var n in new[] { 1, OutingLimits.RailMax })
        {
            var kit = Kit();
            Rail(kit, FeedSorts.Popular, n);
            Rail(kit, FeedSorts.Start, n);
            kit.People.Recommended = Enumerable.Range(0, n < 4 ? 4 : n).Select(i => Person("P" + i)).ToList();
            kit.Counts.Top = Enumerable.Range(1, n).Select(i => City(210000000 + i, "C" + i, 3)).ToList();
            await kit.Reader().HomeAsync(kit.Me);
            Assert.Equal(4, kit.Statements);
        }
    }

    // ------------------------------------------------------------------ destinations

    [Fact]
    public async Task Destinations_honour_the_limit_and_send_no_zero()
    {
        var kit = Kit();
        kit.Counts.Top = Enumerable.Range(1, 40).Select(i => City(210000000 + i, "C" + i.ToString("00"), 50 - i)).ToList();
        var some = await kit.Reader().DestinationsAsync(kit.Me, 7);
        Assert.Equal(7, some.Items.Count);
        Assert.NotNull(some.NextCursor);
        // A larger limit is accepted and served as one page of 20.
        var all = await kit.Reader().DestinationsAsync(kit.Me, OutingLimits.DestinationsMax);
        Assert.Equal(ListPaging.PageSize, all.Items.Count);
        Assert.All(all.Items, d => Assert.True(d.ActivePlans >= 1));
    }

    private static async Task<List<long>> WalkDestinationsAsync(ExploreKit kit, Action<int>? between = null)
    {
        var keys = new List<long>();
        ListPaging.Position? after = null;
        for (var page = 1; ; page++)
        {
            var answer = await kit.Reader().DestinationsAsync(kit.Me, ListPaging.PageSize, after);
            Assert.InRange(answer.Items.Count, 0, ListPaging.PageSize);
            keys.AddRange(answer.Items.Select(d => d.CityKey));
            if (answer.NextCursor is null) return keys;
            Assert.True(ListPaging.TryParse(answer.NextCursor, DestinationRules.CursorList, out after));
            between?.Invoke(page);
            Assert.True(page < 100, "the walk does not end");
        }
    }

    // 45 and more cities with equal counts across the page edges walk to the end once each.
    [Fact]
    public async Task Destinations_page_to_the_last_city_without_a_repeat()
    {
        var kit = Kit();
        kit.Counts.Top = Enumerable.Range(1, 130).Select(i => City(210000000 + i, "C" + i.ToString("000"), 3)).ToList();
        var keys = await WalkDestinationsAsync(kit);
        Assert.Equal(kit.Counts.Top.Select(d => d.CityKey), keys);
    }

    [Fact]
    public async Task Destinations_continue_when_the_anchor_city_leaves_the_list()
    {
        var kit = Kit();
        kit.Counts.Top = Enumerable.Range(1, 45).Select(i => City(210000000 + i, "C" + i.ToString("00"), 100 - i)).ToList();
        var keys = await WalkDestinationsAsync(kit, page =>
        {
            if (page == 1) kit.Counts.Top.RemoveAll(d => d.CityKey == 210000020);
        });
        // The city that slid into the anchor's place is shown; nothing below the position is lost.
        Assert.Equal(45, keys.Distinct().Count());
    }

    [Fact]
    public void A_destination_cursor_of_another_list_is_refused()
    {
        var foreign = KeysetCursor.SignList("popular:x", 1, 0, DestinationRules.AnchorId(210000001), 2);
        Assert.False(ListPaging.TryParse(foreign, DestinationRules.CursorList, out _));
        Assert.False(ListPaging.TryParse("garbage", DestinationRules.CursorList, out _));
        Assert.NotEqual(DestinationRules.AnchorId(1), DestinationRules.AnchorId(2));
    }

    [Fact]
    public async Task A_city_whose_only_live_plans_are_the_callers_own_is_absent_from_both_answers()
    {
        var kit = Kit();
        kit.Counts.Top = [City(210000001, "Nainital", 2), City(210000002, "Bhimtal", 1)];
        kit.Counts.Own = new() { [210000001] = 2 };
        var grid = await kit.Reader().DestinationsAsync(kit.Me, OutingLimits.DestinationsDefault);
        var home = (await kit.Reader().HomeAsync(kit.Me)).Value!;
        Assert.DoesNotContain(grid.Items, d => d.CityKey == 210000001);
        Assert.DoesNotContain(home.Destinations, d => d.CityKey == 210000001);
        Assert.Single(grid.Items);
    }

    [Fact]
    public async Task A_city_with_three_plans_of_which_one_is_the_callers_says_two_and_is_reordered()
    {
        var kit = Kit();
        kit.Counts.Top = [City(210000001, "Almora", 3), City(210000002, "Bhimtal", 2), City(210000003, "Kausani", 1)];
        kit.Counts.Own = new() { [210000001] = 1 };
        var grid = await kit.Reader().DestinationsAsync(kit.Me, OutingLimits.DestinationsDefault);
        Assert.Equal(["Almora", "Bhimtal", "Kausani"], grid.Items.Select(d => d.Name));
        Assert.Equal(2, grid.Items[0].ActivePlans);
        Assert.Equal(3, kit.Counts.Top[0].ActivePlans);
    }

    [Fact]
    public async Task Destinations_cost_one_statement_and_none_when_the_shared_list_is_empty()
    {
        var kit = Kit();
        await kit.Reader().DestinationsAsync(kit.Me, 30);
        Assert.Equal(0, kit.Statements);

        kit.Counts.Top = [City(210000001, "Almora", 3)];
        await kit.Reader().DestinationsAsync(kit.Me, 30);
        Assert.Equal(1, kit.Statements);
        Assert.Equal(0, kit.Facts.Calls);
    }

    // ------------------------------------------------------------------ happening

    [Fact]
    public async Task No_own_district_and_no_city_key_is_location_required()
    {
        var kit = Kit();
        kit.OwnDistrict = null;
        var outcome = await kit.Reader().HappeningAsync(kit.Me, null);
        Assert.Equal(SocialErrorTypes.LocationRequired, outcome.ErrorType);
        Assert.Equal(409, SocialErrorTypes.StatusOf(outcome.ErrorType!));
        Assert.Equal(0, kit.Districts.CityLookups);
    }

    [Fact]
    public async Task A_stored_own_district_that_is_no_longer_active_is_location_required()
    {
        var kit = Kit();
        kit.OwnDistrict = Guid.NewGuid();
        var outcome = await kit.Reader().HappeningAsync(kit.Me, null);
        Assert.Equal(SocialErrorTypes.LocationRequired, outcome.ErrorType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OtherCity)]
    [InlineData(NoDistrictCity)]
    [InlineData(219999999L)]
    public async Task The_own_district_is_the_stored_one_whatever_the_event_city_is(long? eventCity)
    {
        var kit = Kit();
        kit.EventCity = eventCity;
        var happening = (await kit.Reader().HappeningAsync(kit.Me, null)).Value!;
        Assert.True(happening.Own);
        Assert.Equal(DistrictA, happening.District!.Id);
        Assert.Equal([DistrictA], kit.Feed.DistrictsRead);
        Assert.Equal([DistrictA], kit.People.NearDistricts);
        Assert.Equal(0, kit.Districts.CityLookups);
    }

    [Fact]
    public async Task The_own_district_shows_its_events_and_people()
    {
        var kit = Kit();
        kit.Feed.DistrictPage = new PageDto<OutingCardDto> { Items = [Card(Guid.NewGuid(), OutingKinds.Event)], NextCursor = "next" };
        var happening = (await kit.Reader().HappeningAsync(kit.Me, null)).Value!;
        Assert.True(happening.Own);
        Assert.Equal(DistrictA, happening.District!.Id);
        Assert.Equal("Nainital", happening.District.Name);
        Assert.Equal("next", happening.Events.NextCursor);
        Assert.Equal([DistrictA], kit.Feed.DistrictsRead);
        Assert.Equal([DistrictA], kit.People.NearDistricts);
    }

    [Fact]
    public async Task Teleport_without_travel_mode_is_plus_required_travel_mode_and_reads_nothing_of_the_other_district()
    {
        var kit = Kit();
        var outcome = await kit.Reader().HappeningAsync(kit.Me, OtherCity);
        Assert.Equal(SocialErrorTypes.PlusRequired, outcome.ErrorType);
        Assert.Equal(403, SocialErrorTypes.StatusOf(outcome.ErrorType!));
        Assert.Equal(PlusFeatures.TravelMode, outcome.ErrorData!.GetType().GetProperty("feature")!.GetValue(outcome.ErrorData));
        Assert.Empty(kit.Feed.DistrictsRead);
        Assert.Empty(kit.People.NearDistricts);
    }

    [Fact]
    public async Task Teleport_with_travel_mode_shows_the_other_district_and_own_false()
    {
        var kit = Kit();
        kit.Limits = LimitsOf(travelMode: true);
        var happening = (await kit.Reader().HappeningAsync(kit.Me, OtherCity)).Value!;
        Assert.False(happening.Own);
        Assert.Equal(DistrictB, happening.District!.Id);
        Assert.Equal([DistrictB], kit.Feed.DistrictsRead);
    }

    [Fact]
    public async Task A_city_of_the_own_district_needs_no_travel_mode_and_is_own()
    {
        var kit = Kit();
        var happening = (await kit.Reader().HappeningAsync(kit.Me, SameDistrictCity)).Value!;
        Assert.True(happening.Own);
        Assert.Equal(DistrictA, happening.District!.Id);
    }

    [Fact]
    public async Task The_event_city_key_is_own_only_when_its_district_is_the_own_district()
    {
        var kit = Kit();
        var same = (await kit.Reader().HappeningAsync(kit.Me, OwnCity)).Value!;
        Assert.True(same.Own);
        Assert.Equal(DistrictA, same.District!.Id);

        var border = Kit();
        border.OwnDistrict = DistrictB;
        var refused = await border.Reader().HappeningAsync(border.Me, OwnCity);
        Assert.Equal(SocialErrorTypes.PlusRequired, refused.ErrorType);
        Assert.Empty(border.Feed.DistrictsRead);

        border.Limits = LimitsOf(travelMode: true);
        var teleported = (await border.Reader().HappeningAsync(border.Me, OwnCity)).Value!;
        Assert.False(teleported.Own);
        Assert.Equal(DistrictA, teleported.District!.Id);
    }

    [Fact]
    public async Task A_free_viewer_without_an_own_district_cannot_teleport()
    {
        var kit = Kit();
        kit.OwnDistrict = null;
        var outcome = await kit.Reader().HappeningAsync(kit.Me, OwnCity);
        Assert.Equal(SocialErrorTypes.PlusRequired, outcome.ErrorType);
    }

    [Fact]
    public async Task An_unknown_city_key_is_invalid_plan_city_key()
    {
        var kit = Kit();
        kit.Limits = LimitsOf(travelMode: true);
        var outcome = await kit.Reader().HappeningAsync(kit.Me, 219999998);
        Assert.Equal(SocialErrorTypes.InvalidPlan, outcome.ErrorType);
        Assert.Equal("cityKey", outcome.ErrorData!.GetType().GetProperty("field")!.GetValue(outcome.ErrorData));
    }

    [Fact]
    public async Task Catalog_down_refuses_a_teleport_only_the_own_district_needs_no_catalog()
    {
        var kit = Kit();
        kit.Limits = LimitsOf(travelMode: true);
        kit.Districts.CatalogDown = true;
        var own = await kit.Reader().HappeningAsync(kit.Me, null);
        Assert.True(own.Ok, own.ErrorType);
        Assert.Equal(DistrictA, own.Value!.District!.Id);
        Assert.Equal(SocialErrorTypes.CityCatalogUnavailable, (await kit.Reader().HappeningAsync(kit.Me, OtherCity)).ErrorType);
    }

    [Theory]
    [InlineData(false, "locked")]
    [InlineData(true, "open")]
    public async Task A_teleport_to_a_city_outside_every_district_is_district_null_with_empty_people_and_events(bool nearMe, string state)
    {
        var kit = Kit();
        kit.Limits = LimitsOf(nearMe: nearMe, travelMode: true);
        var happening = (await kit.Reader().HappeningAsync(kit.Me, NoDistrictCity)).Value!;
        Assert.Null(happening.District);
        Assert.False(happening.Own);
        Assert.Equal(state, happening.People.State);
        Assert.Empty(happening.People.Items);
        Assert.Equal(0, happening.People.LockedCount);
        Assert.False(happening.People.More);
        Assert.Empty(happening.Events.Items);
        Assert.Null(happening.Events.NextCursor);
        Assert.Empty(kit.Feed.DistrictsRead);
    }

    [Fact]
    public async Task A_teleport_to_a_city_outside_every_district_without_travel_mode_is_plus_required()
    {
        var kit = Kit();
        var outcome = await kit.Reader().HappeningAsync(kit.Me, NoDistrictCity);
        Assert.Equal(SocialErrorTypes.PlusRequired, outcome.ErrorType);
    }

    [Fact]
    public async Task Switch_off_is_state_locked_with_a_count_only()
    {
        var kit = Kit();
        kit.People.NearPool = 9;
        var happening = (await kit.Reader().HappeningAsync(kit.Me, null)).Value!;
        Assert.Equal(NearPeopleStates.Locked, happening.People.State);
        Assert.Empty(happening.People.Items);
        Assert.Equal(OutingLimits.PeopleNearLockedMax, happening.People.LockedCount);
    }

    [Fact]
    public async Task A_teleport_reads_one_district_lookup_and_the_own_district_view_reads_one()
    {
        var kit = Kit();
        kit.Limits = LimitsOf(travelMode: true);
        var teleported = (await kit.Reader().HappeningAsync(kit.Me, OtherCity, TestContext.Current.CancellationToken)).Value!;
        Assert.False(teleported.Own);
        Assert.Equal(1, kit.Districts.CityLookups);
        Assert.Equal(0, kit.Districts.ViewerLookups);

        var same = (await kit.Reader().HappeningAsync(kit.Me, SameDistrictCity, TestContext.Current.CancellationToken)).Value!;
        Assert.True(same.Own);
        Assert.Equal(0, kit.Districts.ViewerLookups);

        await kit.Reader().HappeningAsync(kit.Me, null, TestContext.Current.CancellationToken);
        Assert.Equal(1, kit.Districts.ViewerLookups);
        Assert.Equal(2, kit.Districts.CityLookups);
    }

    [Fact]
    public async Task Happening_budget_is_three_statements_switch_on_and_two_switch_off()
    {
        var on = Kit();
        on.Limits = LimitsOf(nearMe: true);
        on.People.Near = Enumerable.Range(0, 10).Select(i => Person("P" + i)).ToList();
        await on.Reader().HappeningAsync(on.Me, null);
        Assert.Equal(3, on.Statements);

        var off = Kit();
        await off.Reader().HappeningAsync(off.Me, null);
        Assert.Equal(2, off.Statements);
    }
}
