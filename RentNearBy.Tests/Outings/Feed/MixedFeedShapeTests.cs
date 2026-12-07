using System.Reflection;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Feed;

// The four new shapes (EXPLORE_ARCH 4.2): which statement, which scope and which key; event scope per shape; bounded keys with
// no date in a stored key; the SQL of each shape reads LivePublic rows only and is answered by its index.
public class MixedFeedShapeTests
{
    private const long City = 210000001;
    private const long Other = 210000002;

    private static FeedQuery All(long? city = null, string sort = FeedSorts.Start, DateOnly? from = null, DateOnly? to = null, string? who = null)
        => new(FeedKinds.WireAll, city, who, false, null, null, OutingLimits.PageDefault, sort, from, to);

    private static string Sql(string field)
        => (string)typeof(OutingFeedReader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static readonly Guid District = new("fdd36ed4-90b2-547c-a735-ba175ca0e511");
    private const string DistrictPart = "edfdd36ed490b2547ca735ba175ca0e511";
    private static readonly EventScope Own = EventScope.InDistrict(District);

    // Trending and Upcoming (rails and see-all) are plans only: one page for every viewer whatever his event scope.
    [Fact]
    public void Soonest_and_popular_are_plans_only_and_ignore_the_viewer_event_scope()
    {
        foreach (var viewer in new[] { Own, EventScope.All, EventScope.None })
        {
            var byStart = FeedPageSpec.Mixed(All(), viewer);
            Assert.Equal(FeedShape.AllByStart, byStart.Shape);
            Assert.Null(byStart.Events);
            Assert.Equal("pf2:a:s:all:p:x:0", byStart.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
            var popular = FeedPageSpec.Mixed(All(sort: FeedSorts.Popular), viewer);
            Assert.Equal(FeedShape.AllPopular, popular.Shape);
            Assert.Null(popular.Events);
            Assert.Equal("pf2:a:p:all:p:x:0", popular.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        }
        Assert.Equal("pf2:a:p:all:p:x:0:l30", FeedPageSpec.Popular(null).Key(FeedKinds.WireAll, null, null, 30));
    }

    // Trending is plans only; Upcoming is plans and bike rides (never events), on the same literal as ix_trips_feed_at.
    [Fact]
    public void Soonest_and_popular_statements_read_no_event_public_and_personal()
    {
        foreach (var name in new[] { "AllPopularSql", "AllPopularAfterSql", "AllPopularNewSql" })
        {
            var sql = Sql(name);
            Assert.Contains("t.\"Kind\" = 'P'", sql);
            Assert.DoesNotContain("@allEvents", sql);
            Assert.DoesNotContain("@eventDistrict", sql);
            Assert.DoesNotContain("'E'", sql);
        }
        foreach (var name in new[] { "AllByStartSql", "AllByStartWithinSql" })
        {
            var sql = Sql(name);
            Assert.Contains("t.\"Kind\" <> 'E'", sql);
            Assert.DoesNotContain("t.\"Kind\" = 'P'", sql);
            Assert.DoesNotContain("@allEvents", sql);
            Assert.DoesNotContain("@eventDistrict", sql);
        }
        foreach (var spec in new[] { FeedPageSpec.ByStart(null), FeedPageSpec.ByStart(null, OutingLimits.UpcomingDays), FeedPageSpec.Popular(null) })
        {
            var mine = OutingFeedReader.PersonalSql(spec);
            Assert.Contains(spec.Shape == FeedShape.AllPopular ? "t.\"Kind\" = 'P'" : "t.\"Kind\" <> 'E'", mine);
            Assert.DoesNotContain("t.\"Kind\" = 'E'", mine);
            Assert.DoesNotContain("@allEvents", mine);
            Assert.DoesNotContain("@eventDistrict", mine);
            // No public row of the viewer or of a friend is added back: the shared page already holds every public plan.
            Assert.Equal(1, mine.Split("\"Friendships\" pf").Length - 1);
            Assert.DoesNotContain("t.\"Visibility\" <> 'P' OR (", mine);
        }
    }

    // A list of one city: public events inside the viewer's scope only, so a city outside his district carries none of them.
    [Fact]
    public void A_city_list_keeps_the_viewer_event_scope()
    {
        Assert.Equal(DistrictPart, FeedPageSpec.Mixed(All(City), Own).Events!.KeyPart);
        Assert.Equal("ea", FeedPageSpec.Mixed(All(City), EventScope.All).Events!.KeyPart);
        Assert.Equal("e0", FeedPageSpec.Mixed(All(City), EventScope.None).Events!.KeyPart);
        var spec = FeedPageSpec.Mixed(All(City, who: JoinGenders.Women), EventScope.None);
        Assert.Equal(FeedShape.AllCity, spec.Shape);
        Assert.Equal(City, spec.CityKey);
        Assert.Equal(JoinGenders.Women, spec.WhoResidual);
        Assert.Equal("pf2:a:s:c210000001:e0:F:0", spec.Key(FeedKinds.WireAll, JoinGenders.Women, null, OutingLimits.PageDefault));
    }

    [Fact]
    public void A_dated_city_page_is_never_stored_and_its_flight_key_names_the_dates()
    {
        var spec = FeedPageSpec.Mixed(All(City, from: new DateOnly(2026, 12, 10), to: new DateOnly(2026, 12, 12)), EventScope.None);
        Assert.True(spec.HasDates);
        Assert.False(OutingFeedReader.Cacheable(spec, 1, OutingLimits.PageDefault));
        Assert.EndsWith(":f20261210:t20261212", spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
    }

    [Fact]
    public void Stored_keys_are_bounded_and_carry_no_date()
    {
        var undated = new[]
        {
            FeedPageSpec.Mixed(All(), EventScope.None), FeedPageSpec.Mixed(All(sort: FeedSorts.Popular), EventScope.All),
            FeedPageSpec.Mixed(All(City), Own), FeedPageSpec.District(Guid.NewGuid(), null),
        };
        foreach (var spec in undated)
        {
            Assert.True(OutingFeedReader.Cacheable(spec, 1, OutingLimits.PageDefault));
            Assert.True(OutingFeedReader.Cacheable(spec, OutingLimits.CachedFeedPages, OutingLimits.PageDefault));
            Assert.False(OutingFeedReader.Cacheable(spec, OutingLimits.CachedFeedPages + 1, OutingLimits.PageDefault));
            var key = spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault);
            Assert.DoesNotMatch(@":f\d{8}", key);
            Assert.StartsWith(OutingFeedKeys.Prefix, key);
        }
        Assert.False(OutingFeedReader.Cacheable(FeedPageSpec.Mixed(All(), EventScope.None), 1, 7));
        Assert.True(OutingFeedReader.Cacheable(FeedPageSpec.Mixed(All(sort: FeedSorts.Popular), EventScope.None), 1, 7));
    }

    [Fact]
    public void District_events_are_the_events_family_with_a_district_scope()
    {
        var id = Guid.NewGuid();
        var spec = FeedPageSpec.District(id, null);
        Assert.Equal(FeedShape.EventsDistrict, spec.Shape);
        Assert.Equal(id, spec.DistrictId);
        Assert.Null(spec.Events);
        Assert.Equal($"pf2:e:d{id:N}:x:0", spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.Equal(OutingFeedKeys.Page(OutingKinds.Event, OutingFeedKeys.DistrictScope(id), null, "c", 20), spec.Key("x", null, "c", 20));
    }

    [Fact]
    public void Old_shapes_keep_their_keys()
    {
        var plans = FeedPageSpec.Of(new FeedQuery(OutingKinds.Plan, null, null, false, null, null, OutingLimits.PageDefault), []);
        Assert.Equal("pf2:p:all:x:0", plans.Key(OutingKinds.Plan, null, null, OutingLimits.PageDefault));
        var district = Guid.NewGuid();
        var events = FeedPageSpec.EventsNear(new FeedQuery(OutingKinds.Event, City, null, true, null, null, OutingLimits.PageDefault), [City],
            district);
        Assert.Equal($"pf2:e:n210000001:d{district:N}:x:0", events.Key(OutingKinds.Event, null, null, OutingLimits.PageDefault));
        Assert.Null(plans.Events);
        Assert.False(plans.HasDates);
    }

    [Fact]
    public void Soonest_starts_at_midnight_ist_today_and_the_other_soonest_shapes_below_every_row()
    {
        var now = new DateTime(2026, 12, 2, 20, 0, 0, DateTimeKind.Utc); // 01:30 IST on 3 December
        Assert.Equal(IstTime.IstMidnightUtc(new DateOnly(2026, 12, 3)), OutingFeedReader.FirstAt(FeedShape.AllByStart, now));
        Assert.Equal(Guid.Empty, OutingFeedReader.FirstId(FeedShape.AllByStart));
        Assert.Equal(DateTime.MinValue.Year, OutingFeedReader.FirstAt(FeedShape.AllCity, now).Year);
        Assert.Equal(DateTime.MinValue.Year, OutingFeedReader.FirstAt(FeedShape.EventsDistrict, now).Year);
        Assert.Equal(9999, OutingFeedReader.FirstAt(FeedShape.PlansAll, now).Year);
    }

    [Fact]
    public void Every_city_statement_reads_live_public_rows_with_the_event_scope()
    {
        foreach (var name in new[] { "AllCitySql", "AllCityDatesSql" })
        {
            var sql = Sql(name);
            Assert.Contains(OutingSql.LivePublic("t"), sql);
            Assert.Contains("(t.\"Kind\" <> 'E' OR @allEvents OR t.\"DistrictId\" = @eventDistrict)", sql);
            Assert.DoesNotContain("OFFSET", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("LIKE", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("t.\"FeedAt\"", sql);
        }
        var district = Sql("EventsDistrictSql");
        Assert.Contains(OutingSql.LivePublic("t"), district);
        Assert.Contains("t.\"DistrictId\" = @district", district);
        Assert.Contains("ORDER BY t.\"EventAt\", t.\"Id\"", district);
    }

    [Fact]
    public void Each_shape_orders_by_its_index()
    {
        Assert.Contains("ORDER BY t.\"FeedAt\", t.\"Id\" LIMIT @take", Sql("AllByStartSql"));
        Assert.Contains("ORDER BY t.\"FeedAt\", t.\"Id\" LIMIT @take", Sql("AllCitySql"));
        var first = Sql("AllPopularSql");
        Assert.Contains("ORDER BY t.\"MemberCount\" DESC, t.\"FeedAt\", t.\"Id\" LIMIT @take", first);
        Assert.Contains("t.\"MemberCount\" > 0", first);
        // Then the outings nobody joined, newest first, in the same statement.
        Assert.Contains("t.\"MemberCount\" = 0", first);
        Assert.Contains("ORDER BY t.\"CreatedAt\" DESC, t.\"Id\" DESC LIMIT @take", first);
        Assert.Contains("ORDER BY x.\"Members\" DESC", first);
        // The first page has no position; every later one is the keyset in two ranges, each ordered as the index.
        Assert.DoesNotContain("(t.\"FeedAt\", t.\"Id\") >", Sql("AllPopularSql"));
        var after = Sql("AllPopularAfterSql");
        Assert.Contains("t.\"MemberCount\" = @m AND (t.\"FeedAt\", t.\"Id\") > (@at, @id)", after);
        Assert.Contains("t.\"MemberCount\" < @m", after);
        Assert.Contains("UNION ALL", after);
        Assert.Equal(2, after.Split("t.\"MemberCount\" > 0").Length - 1);
        Assert.Equal(2, after.Split("ORDER BY t.\"MemberCount\" DESC, t.\"FeedAt\", t.\"Id\" LIMIT @take").Length - 1);
        Assert.Equal(3, after.Split(OutingSql.LivePublic("t")).Length - 1);
        Assert.Equal(3, after.Split("t.\"Kind\" = 'P'").Length - 1);
        Assert.Equal(3, after.Split("(@who::text IS NULL OR t.\"JoinGender\" = @who)").Length - 1);
        Assert.DoesNotContain("OFFSET", after, StringComparison.OrdinalIgnoreCase);
        // Inside the new part the position is (created, id), newest first.
        var fresh = Sql("AllPopularNewSql");
        Assert.Contains("t.\"MemberCount\" = 0", fresh);
        Assert.Contains("(t.\"CreatedAt\", t.\"Id\") < (@at, @id)", fresh);
        Assert.Contains(OutingSql.LivePublic("t"), fresh);
        Assert.DoesNotContain("t.\"MemberCount\" > 0", fresh);
    }

    [Fact]
    public void The_around_statements_read_one_index_range_per_city_with_events_of_the_listed_cities_only()
    {
        foreach (var name in new[] { "AllKeysSql", "AllKeysDatesSql" })
        {
            var sql = Sql(name);
            Assert.Contains(OutingSql.LivePublic("t"), sql);
            Assert.Contains("unnest(@keys)", sql);
            Assert.Contains("t.\"CityKey\" = k.key", sql);
            Assert.Contains("(t.\"Kind\" <> 'E' OR (k.key = ANY(@eventKeys) AND (@allEvents OR t.\"DistrictId\" = @eventDistrict)))", sql);
            Assert.Contains("(t.\"FeedAt\", t.\"Id\") > (@at, @id)", sql);
            Assert.Contains("ORDER BY t.\"FeedAt\", t.\"Id\" LIMIT @take", sql);
            Assert.DoesNotContain("OFFSET", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("LIKE", sql, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("t.\"StartDate\" <= @to AND t.\"EndDate\" >= @from", Sql("AllKeysDatesSql"));
        Assert.Contains("t.\"WindowUntil\" >= @from", Sql("AllKeysDatesSql"));
        Assert.Contains("t.\"FeedAt\" >= @fromAt AND t.\"FeedAt\" < @toAt", Sql("AllKeysDatesSql"));
    }

    [Fact]
    public void Around_cities_are_the_others_inside_150_and_50_km_at_most_forty()
    {
        var centre = new TripCityInfo { CityKey = 1, Latitude = 29.0, Longitude = 79.0 };
        var near = new TripCityInfo { CityKey = 2, Latitude = 29.4, Longitude = 79.0 };   // about 44 km
        var edge = new TripCityInfo { CityKey = 3, Latitude = 29.5, Longitude = 79.0 };   // about 56 km
        var far = new TripCityInfo { CityKey = 4, Latitude = 30.3, Longitude = 79.0 };    // about 145 km
        var out_ = new TripCityInfo { CityKey = 5, Latitude = 30.4, Longitude = 79.0 };   // about 156 km
        var (plans, events) = OutingFeedReader.AroundKeys(1, [centre, near, edge, far, out_]);
        Assert.Equal(new long[] { 2, 3, 4 }, plans);
        Assert.Equal(new long[] { 2 }, events);

        var many = Enumerable.Range(1, 100).Select(i => new TripCityInfo { CityKey = i, Latitude = 29.0 + i * 0.001, Longitude = 79.0 }).ToList();
        var (capped, _) = OutingFeedReader.AroundKeys(1, many);
        Assert.Equal(OutingFeedReader.NearKeysMax, capped.Count);
        Assert.DoesNotContain(1L, capped);
        Assert.Contains((long)OutingFeedReader.NearKeysMax + 1, capped);

        Assert.Empty(OutingFeedReader.AroundKeys(999, [centre, near]).Plans);
        Assert.Empty(OutingFeedReader.AroundKeys(1, [centre]).Plans);
    }

    [Fact]
    public void An_around_page_keys_the_effective_event_scope()
    {
        var q = All(City) with { Around = true };
        long[] plans = [Other, 210000003];
        long[] nearEvents = [Other];

        var free = FeedPageSpec.Around(q, EventScope.None, plans, nearEvents);
        Assert.Equal(FeedShape.AllAround, free.Shape);
        Assert.Equal(plans, free.Keys);
        Assert.Empty(free.EventKeys!);
        Assert.Equal("pf2:a:s:r210000001:e0:x:0", free.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));

        Assert.Equal(nearEvents, free.NearEventKeys);

        var mine = FeedPageSpec.Around(q, Own, plans, nearEvents);
        Assert.Equal(nearEvents, mine.EventKeys);
        Assert.Equal($"pf2:a:s:r210000001:{DistrictPart}:x:0", mine.Key(FeedKinds.WireAll, null, null, 20));

        var travel = FeedPageSpec.Around(q, EventScope.All, plans, nearEvents);
        Assert.Equal(nearEvents, travel.EventKeys);
        Assert.Equal("pf2:a:s:r210000001:ea:x:0", travel.Key(FeedKinds.WireAll, null, null, 20));

        var dated = FeedPageSpec.Around(q with { From = new DateOnly(2026, 12, 10), To = new DateOnly(2026, 12, 12) }, EventScope.None, plans, nearEvents);
        Assert.False(OutingFeedReader.Cacheable(dated, 1, OutingLimits.PageDefault));
        Assert.True(OutingFeedReader.Cacheable(free, OutingLimits.CachedFeedPages, OutingLimits.PageDefault));
        Assert.False(OutingFeedReader.Cacheable(free, OutingLimits.CachedFeedPages + 1, OutingLimits.PageDefault));
    }

    [Fact]
    public void The_date_window_is_exact_overlap_rough_window_open_and_event_day_inside()
    {
        var sql = Sql("AllCityDatesSql");
        Assert.Contains("t.\"StartDate\" <= @to AND t.\"EndDate\" >= @from", sql);
        Assert.Contains("t.\"WindowUntil\" >= @from", sql);
        Assert.Contains("t.\"FeedAt\" >= @fromAt AND t.\"FeedAt\" < @toAt", sql);
    }

    [Fact]
    public void Warm_up_has_the_plans_only_soonest_and_popular_pages_and_all_latest_events()
    {
        var keys = OutingFeedReader.WarmMixedSpecs.Select(s => s.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault)).ToList();
        Assert.Equal(new[] { "pf2:a:s:all:p:x:0:d20", "pf2:a:p:all:p:x:0", "pf2:e:latest:ea:x:0" }, keys);
    }

    // "Upcoming": the soonest list cut at 00:00 IST of today + days, without open-date plans, under its own key.
    [Fact]
    public void The_days_window_is_its_own_statement_and_key()
    {
        var sql = Sql("AllByStartWithinSql");
        Assert.Contains(OutingSql.LivePublic("t"), sql);
        Assert.Contains("(t.\"FeedAt\", t.\"Id\") > (@at, @id)", sql);
        Assert.Contains("t.\"FeedAt\" < @until", sql);
        Assert.Contains("t.\"DateMode\" IS DISTINCT FROM 'R'", sql);
        Assert.Contains("ORDER BY t.\"FeedAt\", t.\"Id\" LIMIT @take", sql);
        var home = FeedPageSpec.Mixed(All(sort: FeedSorts.Start) with { Days = 20 }, EventScope.None);
        Assert.Equal(20, home.Days);
        Assert.Equal("pf2:a:s:all:p:x:0:d20", home.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.Equal(20, OutingLimits.UpcomingDays);
    }

    // Explore home "Latest Events": events from anywhere, newest created first; no city, scope or gender term; its own key
    // under pf: (never the plans first page).
    [Fact]
    public void Latest_events_are_every_live_public_event_newest_created_first_under_their_own_key()
    {
        var sql = Sql("EventsNewestSql");
        Assert.Contains(OutingSql.LivePublic("t"), sql);
        Assert.Contains("t.\"Kind\" = 'E'", sql);
        Assert.Contains("ORDER BY t.\"CreatedAt\" DESC, t.\"Id\" DESC LIMIT @take", sql);
        foreach (var term in new[] { "CityKey", "DistrictId", "JoinGender", "@who" }) Assert.DoesNotContain(term, sql);

        var spec = FeedPageSpec.LatestEvents(EventScope.All);
        Assert.Equal("pf2:e:latest:ea:x:0", spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.Null(spec.DistrictId);
        var ofDistrict = FeedPageSpec.LatestEvents(Own);
        Assert.Equal(District, ofDistrict.DistrictId);
        Assert.Equal($"pf2:e:latest:{DistrictPart}:x:0", ofDistrict.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        var districtSql = Sql("EventsNewestDistrictSql");
        Assert.Contains(OutingSql.LivePublic("t"), districtSql);
        Assert.Contains("t.\"DistrictId\" = @district", districtSql);
        Assert.Contains("ORDER BY t.\"CreatedAt\" DESC, t.\"Id\" DESC LIMIT @take", districtSql);
        var now = DateTime.UtcNow;
        Assert.True(OutingFeedReader.FirstAt(spec.Shape, now) > now.AddYears(100));
        Assert.Equal(OutingFeedReader.FirstId(FeedShape.PlansAll), OutingFeedReader.FirstId(spec.Shape));
    }

    [Fact]
    public void Destination_statements_count_live_public_plans_only()
    {
        Assert.Contains(OutingSql.LivePublic("t"), DestinationCounts.TopSql);
        Assert.Contains("t.\"Kind\" = 'P'", DestinationCounts.TopSql);
        Assert.Contains("GROUP BY t.\"CityKey\"", DestinationCounts.TopSql);
        Assert.DoesNotContain("LIMIT", DestinationCounts.TopSql);
    }
}
