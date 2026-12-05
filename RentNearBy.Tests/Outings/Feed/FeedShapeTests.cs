using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Feed;

// Key family, statement choice and near-me keys of the feed: bounded keys, one statement per shape, women-only on its own
// partial index, near me = catalog city keys.
public class FeedShapeTests
{
    private const long City = 210000001;

    private static FeedQuery Q(string kind = OutingKinds.Plan, long? city = null, string? who = null, bool near = false)
        => new(kind, city, who, near, null, null, OutingLimits.PageDefault);

    [Fact]
    public void Warm_up_key_of_the_plans_first_page_is_pf_p_all_x_0()
        => Assert.Equal("pf2:p:all:x:0", OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.ScopeAll, null, null, OutingLimits.PageDefault));

    [Fact]
    public void Keys_carry_kind_scope_who_cursor_and_a_non_default_limit()
    {
        Assert.Equal("pf2:e:c210000001:F:abc", OutingFeedKeys.Page(OutingKinds.Event, OutingFeedKeys.CityScope(City), JoinGenders.Women, "abc", 20));
        Assert.Equal("pf2:p:n210000001:x:0:l7", OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.NearScope(City), null, null, 7));
        Assert.Equal("pf2:p:all:x:0:lock", OutingFeedKeys.Lock("pf2:p:all:x:0"));
        Assert.Equal("pf2:p:all:x:0:stale", OutingFeedKeys.Stale("pf2:p:all:x:0"));
    }

    [Theory]
    [InlineData(OutingKinds.Plan, null, null, false, FeedShape.PlansAll, "all")]
    [InlineData(OutingKinds.Plan, null, JoinGenders.Men, false, FeedShape.PlansAll, "all")]
    [InlineData(OutingKinds.Plan, null, JoinGenders.Women, false, FeedShape.PlansWomen, "all")]
    [InlineData(OutingKinds.Plan, City, JoinGenders.Women, false, FeedShape.PlansCity, "c210000001")]
    [InlineData(OutingKinds.Plan, City, null, true, FeedShape.PlansNear, "n210000001")]
    public void Shape_and_scope(string kind, long? city, string? who, bool near, FeedShape shape, string scope)
    {
        var spec = FeedPageSpec.Of(Q(kind, city, who, near), near ? [City] : []);
        Assert.Equal(shape, spec.Shape);
        Assert.Equal(scope, spec.Scope);
    }

    [Fact]
    public void The_events_of_a_city_are_a_district_page_never_a_city_page()
        => Assert.Throws<ArgumentException>(() => FeedPageSpec.Of(Q(OutingKinds.Event, City), []));

    [Fact]
    public void Events_near_a_city_are_gated_to_one_district_and_keyed_by_it()
    {
        var district = Guid.NewGuid();
        var spec = FeedPageSpec.EventsNear(Q(OutingKinds.Event, City, null, true), [City], district);
        Assert.Equal(FeedShape.EventsNear, spec.Shape);
        Assert.Equal(district, spec.DistrictId);
        Assert.Equal($"n210000001:d{district:N}", spec.Scope);
        Assert.NotEqual(spec.Key(OutingKinds.Event, null, null, 20),
            FeedPageSpec.EventsNear(Q(OutingKinds.Event, City, null, true), [City], Guid.NewGuid()).Key(OutingKinds.Event, null, null, 20));
        Assert.Contains("t.\"DistrictId\" = @district", OutingFeedReader.PersonalSql(spec));
        Assert.Throws<ArgumentException>(() => FeedPageSpec.Of(Q(OutingKinds.Event, City, null, true), [City]));
    }

    [Fact]
    public void Women_only_page_has_no_residual_parameter()
        => Assert.Null(FeedPageSpec.Of(Q(who: JoinGenders.Women), []).WhoResidual);

    [Fact]
    public void Id_page_round_trips_and_garbage_is_a_miss()
    {
        var page = new FeedIdPage([Guid.NewGuid(), Guid.NewGuid()], "next-cursor");
        var back = FeedIdPage.Parse(page.Serialize())!;
        Assert.Equal(page.Ids, back.Ids);
        Assert.Equal("next-cursor", back.NextCursor);
        Assert.Empty(FeedIdPage.Parse(FeedIdPage.Empty.Serialize())!.Ids);
        Assert.Null(FeedIdPage.Parse(FeedIdPage.Empty.Serialize())!.NextCursor);
        Assert.Null(FeedIdPage.Parse("x|not-a-guid"));
        Assert.Null(FeedIdPage.Parse(null));
    }

    [Fact]
    public void Near_keys_keep_the_centre_and_cities_inside_the_radius_only()
    {
        var nainital = new TripCityInfo { CityKey = 1, Latitude = 29.38, Longitude = 79.45 };
        var almora = new TripCityInfo { CityKey = 2, Latitude = 29.6, Longitude = 79.66 };
        var manali = new TripCityInfo { CityKey = 3, Latitude = 32.24, Longitude = 77.19 };
        var keys = OutingFeedReader.NearCityKeys(nainital, [manali, almora, nainital], OutingLimits.EventsNearKm, 40);
        Assert.Equal(new[] { 1L, 2L }, keys);
    }

    [Fact]
    public void Near_keys_are_capped()
    {
        var origin = new TripCityInfo { CityKey = 1, Latitude = 29.0, Longitude = 79.0 };
        var cities = Enumerable.Range(1, 100).Select(i => new TripCityInfo { CityKey = i, Latitude = 29.0 + i * 0.001, Longitude = 79.0 }).ToList();
        var keys = OutingFeedReader.NearCityKeys(origin, cities, OutingLimits.PlansNearKm, OutingFeedReader.NearKeysMax);
        Assert.Equal(OutingFeedReader.NearKeysMax, keys.Count);
        Assert.Contains(1L, keys);
    }

    [Fact]
    public void Distance_is_haversine_km()
        => Assert.InRange(OutingFeedReader.DistanceKm(29.38, 79.45, 29.6, 79.66), 30, 33);

    [Fact]
    public void Every_feed_statement_reads_only_live_public_rows()
    {
        foreach (var name in new[] { "PlansAllSql", "PlansWomenSql", "PlansCitySql", "PlansNearSql", "EventsNearSql" })
        {
            var sql = (string)typeof(OutingFeedReader).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            Assert.Contains(OutingSql.LivePublic("t"), sql);
            Assert.DoesNotContain("OFFSET", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("LIKE", sql, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains(OutingSql.ListVisible("t", "@me"), OutingFeedReader.OverlaySql);
        Assert.Contains(OutingSql.NotBlocked("t", "@me"), OutingFeedReader.OverlaySql);
        Assert.Contains(OutingSql.NoBlockWithMembers("t", "@me"), OutingFeedReader.OverlaySql);
        // The viewer's own outings stay in the lists, as owner cards.
        Assert.DoesNotContain("NOT " + OutingSql.IsOwner("t", "@me"), OutingFeedReader.OverlaySql);
        Assert.Contains("AND (" + OutingSql.IsOwner("t", "@me"), OutingFeedReader.OverlaySql);
        Assert.Contains("AS \"IsOwner\"", OutingFeedReader.OverlaySql);
    }
}
