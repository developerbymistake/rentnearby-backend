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

    [Fact]
    public void Soonest_and_popular_are_the_all_scope_with_the_viewer_event_scope()
    {
        var byStart = FeedPageSpec.Mixed(All(), EventScope.City(City));
        Assert.Equal(FeedShape.AllByStart, byStart.Shape);
        Assert.Equal("pf:a:s:all:ec210000001:x:0", byStart.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        var popular = FeedPageSpec.Mixed(All(sort: FeedSorts.Popular), EventScope.All);
        Assert.Equal(FeedShape.AllPopular, popular.Shape);
        Assert.Equal("pf:a:p:all:ea:x:0", popular.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.Equal("pf:a:p:all:e0:x:0:l30", FeedPageSpec.Mixed(All(sort: FeedSorts.Popular), EventScope.None)
            .Key(FeedKinds.WireAll, null, null, 30));
    }

    [Fact]
    public void A_city_list_has_events_only_for_the_own_event_city_or_travel_mode()
    {
        Assert.Equal("ea", FeedPageSpec.Mixed(All(City), EventScope.City(City)).Events!.KeyPart);
        Assert.Equal("e0", FeedPageSpec.Mixed(All(City), EventScope.City(Other)).Events!.KeyPart);
        Assert.Equal("ea", FeedPageSpec.Mixed(All(City), EventScope.All).Events!.KeyPart);
        Assert.Equal("e0", FeedPageSpec.Mixed(All(City), EventScope.None).Events!.KeyPart);
        var spec = FeedPageSpec.Mixed(All(City, who: JoinGenders.Women), EventScope.None);
        Assert.Equal(FeedShape.AllCity, spec.Shape);
        Assert.Equal(City, spec.CityKey);
        Assert.Equal(JoinGenders.Women, spec.WhoResidual);
        Assert.Equal("pf:a:s:c210000001:e0:F:0", spec.Key(FeedKinds.WireAll, JoinGenders.Women, null, OutingLimits.PageDefault));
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
            FeedPageSpec.Mixed(All(City), EventScope.City(City)), FeedPageSpec.District(Guid.NewGuid(), null),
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
        Assert.Equal($"pf:e:d{id:N}:x:0", spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.Equal(OutingFeedKeys.Page(OutingKinds.Event, OutingFeedKeys.DistrictScope(id), null, "c", 20), spec.Key("x", null, "c", 20));
    }

    [Fact]
    public void Old_shapes_keep_their_keys()
    {
        var plans = FeedPageSpec.Of(new FeedQuery(OutingKinds.Plan, null, null, false, null, null, OutingLimits.PageDefault), []);
        Assert.Equal("pf:p:all:x:0", plans.Key(OutingKinds.Plan, null, null, OutingLimits.PageDefault));
        var events = FeedPageSpec.Of(new FeedQuery(OutingKinds.Event, City, null, false, null, null, OutingLimits.PageDefault), []);
        Assert.Equal("pf:e:c210000001:x:0", events.Key(OutingKinds.Event, null, null, OutingLimits.PageDefault));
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
    public void Every_new_statement_reads_live_public_rows_with_the_event_scope()
    {
        foreach (var name in new[] { "AllByStartSql", "AllPopularSql", "AllCitySql", "AllCityDatesSql" })
        {
            var sql = Sql(name);
            Assert.Contains(OutingSql.LivePublic("t"), sql);
            Assert.Contains("(t.\"Kind\" = 'P' OR @allEvents OR t.\"CityKey\" = @eventCity)", sql);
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
        Assert.Contains("ORDER BY t.\"MemberCount\" DESC, t.\"FeedAt\", t.\"Id\" LIMIT @take", Sql("AllPopularSql"));
        Assert.Contains("t.\"MemberCount\" > 0", Sql("AllPopularSql"));
        Assert.DoesNotContain("(t.\"FeedAt\", t.\"Id\") >", Sql("AllPopularSql"));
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
    public void Warm_up_has_soonest_and_popular_for_all_events_and_plans_only()
    {
        var keys = OutingFeedReader.WarmMixedSpecs.Select(s => s.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault)).ToList();
        Assert.Equal(new[] { "pf:a:s:all:ea:x:0", "pf:a:s:all:e0:x:0", "pf:a:p:all:ea:x:0", "pf:a:p:all:e0:x:0" }, keys);
    }

    [Fact]
    public void Destination_statements_count_live_public_plans_only()
    {
        Assert.Contains(OutingSql.LivePublic("t"), DestinationCounts.TopSql);
        Assert.Contains("t.\"Kind\" = 'P'", DestinationCounts.TopSql);
        Assert.Contains("GROUP BY t.\"CityKey\"", DestinationCounts.TopSql);
        Assert.Contains(OutingSql.LivePublic("t"), DestinationCounts.OwnSql);
        Assert.Contains("t.\"OwnerUserId\" = @me AND t.\"Kind\" = 'P'", DestinationCounts.OwnSql);
        Assert.True(DestinationCounts.CountRows >= OutingLimits.DestinationsMax);
    }
}
