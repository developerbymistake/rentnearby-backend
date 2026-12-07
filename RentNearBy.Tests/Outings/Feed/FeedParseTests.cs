using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Feed;

// GET /trips/feed parse matrix (EXPLORE_ARCH 4.2): every invalid member names its field, the first one wins, and a call
// without the new members parses exactly as before.
public class FeedParseTests
{
    private const long City = 210000001;
    private static readonly DateOnly Today = new(2026, 12, 2);
    private static readonly string District = Guid.NewGuid().ToString();

    private static TripFeedHandlers.ParsedFeed P(
        string? kind = null, long? city = null, string? who = null, bool? near = null, string? cursor = null, int? limit = null,
        string? sort = null, string? district = null, string? from = null, string? to = null, bool? around = null)
        => TripFeedHandlers.Parse(kind, city, who, near, cursor, limit, sort, district, from, to, Today, around);

    private static void Field(string expected, TripFeedHandlers.ParsedFeed parsed)
    {
        Assert.Null(parsed.Query);
        Assert.False(parsed.BadCursor);
        Assert.Equal(expected, parsed.Field);
    }

    [Fact]
    public void Old_calls_parse_as_before()
    {
        var plans = TripFeedHandlers.Parse(null, null, null, null, null, null).Query!;
        Assert.Equal(new FeedQuery(OutingKinds.Plan, null, null, false, null, null, OutingLimits.PageDefault), plans);
        var events = TripFeedHandlers.Parse("event", City, "F", null, null, 10).Query!;
        Assert.Equal(new FeedQuery(OutingKinds.Event, City, "F", false, null, null, 10), events);
        var near = TripFeedHandlers.Parse("plan", City, null, true, null, null).Query!;
        Assert.Equal(new FeedQuery(OutingKinds.Plan, City, null, true, null, null, OutingLimits.PageDefault), near);
    }

    [Fact]
    public void Old_refusals_are_unchanged()
    {
        Field("kind", TripFeedHandlers.Parse("trip", null, null, null, null, null));
        Field("cityKey", TripFeedHandlers.Parse(null, 0, null, null, null, null));
        Field("who", TripFeedHandlers.Parse(null, null, "X", null, null, null));
        Field("cityKey", TripFeedHandlers.Parse("event", null, null, null, null, null));
        Field("cityKey", TripFeedHandlers.Parse(null, null, null, true, null, null));
        Field("limit", TripFeedHandlers.Parse(null, null, null, null, null, 0));
        Field("limit", TripFeedHandlers.Parse(null, null, null, null, null, OutingLimits.PageMax + 1));
        Assert.True(TripFeedHandlers.Parse(null, null, null, null, "garbage", null).BadCursor);
    }

    [Fact]
    public void Kind_all_defaults_to_start()
    {
        var q = P("all").Query!;
        Assert.Equal(FeedKinds.WireAll, q.Kind);
        Assert.Equal(FeedSorts.Start, q.Sort);
        Assert.Null(q.CityKey);
        Assert.Null(q.DistrictId);
    }

    [Theory]
    [InlineData("plan", "new", null, true)]
    [InlineData("plan", "start", null, false)]
    [InlineData("plan", "popular", null, false)]
    [InlineData("event", "start", City, true)]
    [InlineData("event", "new", City, false)]
    [InlineData("event", "popular", City, false)]
    [InlineData("all", "start", null, true)]
    [InlineData("all", "start", City, true)]
    [InlineData("all", "popular", null, true)]
    [InlineData("all", "popular", City, false)]
    [InlineData("all", "new", null, true)]
    [InlineData("all", "new", City, true)]
    [InlineData("all", "soonest", null, false)]
    public void Sort_rules(string kind, string sort, long? city, bool ok)
    {
        var parsed = P(kind, city, sort: sort);
        if (ok) Assert.Equal(sort, parsed.Query!.Sort);
        else Field("sort", parsed);
    }

    // Join a Trip "All": newest created first, cityKey = the event city; never around, from / to or days.
    [Fact]
    public void All_newest_takes_the_event_city_and_nothing_else()
    {
        var q = P("all", City, who: "F", sort: "new").Query!;
        Assert.Equal(FeedKinds.WireAll, q.Kind);
        Assert.Equal(FeedSorts.New, q.Sort);
        Assert.Equal(City, q.CityKey);
        Assert.Equal("F", q.Who);
        Assert.False(q.Around);
        Assert.Null(P("all", sort: "new").Query!.CityKey);
        Field("around", P("all", City, sort: "new", around: true));
        Field("from", P("all", City, sort: "new", from: "2026-12-10"));
        Field("to", P("all", City, sort: "new", to: "2026-12-12"));
    }

    // A limit above 30 is still refused (the reader serves 20 at most); only the signed popular cursor opens a later page.
    [Fact]
    public void Popular_takes_at_most_thirty_and_only_its_own_cursor()
    {
        Assert.Equal(OutingLimits.PopularPageMax, P("all", sort: "popular", limit: OutingLimits.PopularPageMax).Query!.Limit);
        Field("limit", P("all", sort: "popular", limit: OutingLimits.PopularPageMax + 1));

        var at = new DateTime(2026, 12, 10, 4, 30, 0, DateTimeKind.Utc);
        var id = Guid.NewGuid();
        var own = KeysetCursor.SignList(OutingFeedKeys.PopularList(null), 7, at.Ticks, id, 3);
        var q = P("all", sort: "popular", cursor: own).Query!;
        Assert.Equal(new FeedCursor(at, id, 3, 7), q.Cursor);
        Assert.Equal(own, q.CursorText);

        var time = KeysetCursor.Sign(at, id, 2);
        Assert.True(P("all", sort: "popular", cursor: time).BadCursor);
        Assert.True(P("all", sort: "popular", who: JoinGenders.Women, cursor: own).BadCursor);
        Assert.True(P("all", sort: "popular", cursor: "garbage").BadCursor);
        Assert.True(P("all", sort: "popular", cursor: own[..^2] + (own[^2] == 'A' ? "BB" : "AA")).BadCursor);
        Assert.True(P("all", cursor: own).BadCursor);
        Assert.NotNull(P("all", cursor: time).Query!.Cursor);
    }

    [Fact]
    public void Around_needs_all_and_a_city_and_is_never_with_near_or_popular()
    {
        var q = P("all", City, around: true).Query!;
        Assert.True(q.Around);
        Assert.Equal(City, q.CityKey);
        Assert.True(P("all", City, from: "2026-12-10", to: "2026-12-12", around: true, who: JoinGenders.Women).Query!.Around);
        Assert.False(P("all", City).Query!.Around);
        Assert.False(P("all", City, around: false).Query!.Around);
        Assert.False(P("plan", around: false).Query!.Around);

        Field("around", P("all", around: true));
        Field("around", P("plan", City, around: true));
        Field("around", P("event", City, around: true));
        Field("around", P(city: City, around: true));
        Field("around", P("event", around: true, district: District));
        Field("near", P("all", City, near: true, around: true));
        Field("sort", P("all", City, sort: "popular", around: true));
        Field("around", P("all", sort: "popular", around: true));
        Field("around", P("all", around: true, limit: 0));
        Assert.NotNull(P("all", City, around: true, cursor: KeysetCursor.Sign(DateTime.UtcNow, Guid.NewGuid(), 2)).Query!.Cursor);
    }

    [Fact]
    public void Near_is_never_with_all_or_a_district()
    {
        Field("near", P("all", City, near: true));
        Field("near", P("event", near: true, district: District));
    }

    [Fact]
    public void District_only_with_events_and_never_with_a_city()
    {
        var q = P("event", district: District).Query!;
        Assert.Equal(Guid.Parse(District), q.DistrictId);
        Assert.Null(q.CityKey);
        Field("districtId", P("plan", district: District));
        Field("districtId", P("all", district: District));
        Field("districtId", P("event", City, district: District));
        Field("districtId", P("event", district: "not-a-guid"));
        Field("districtId", P("event", district: Guid.Empty.ToString()));
    }

    [Fact]
    public void Dates_need_all_and_a_city_and_come_as_a_pair()
    {
        var q = P("all", City, from: "2026-12-10", to: "2026-12-12").Query!;
        Assert.Equal(new DateOnly(2026, 12, 10), q.From);
        Assert.Equal(new DateOnly(2026, 12, 12), q.To);
        Field("from", P("all", from: "2026-12-10", to: "2026-12-12"));
        Field("from", P("plan", City, from: "2026-12-10", to: "2026-12-12"));
        Field("to", P("event", City, to: "2026-12-12"));
        Field("to", P("all", City, from: "2026-12-10"));
        Field("from", P("all", City, to: "2026-12-12"));
    }

    [Theory]
    [InlineData("2026-12-01", "2026-12-01", null)]
    [InlineData("2026-11-30", "2026-12-01", "from")]
    [InlineData("2026-12-10", "2026-12-09", "to")]
    [InlineData("2026-12-10", "2027-12-10", null)]
    [InlineData("2026-12-10", "2027-12-11", "to")]
    [InlineData("10-12-2026", "2026-12-12", "from")]
    [InlineData("2026-12-10", "2026-13-01", "to")]
    public void Date_bounds(string from, string to, string? field)
    {
        var parsed = P("all", City, from: from, to: to);
        if (field is null) Assert.NotNull(parsed.Query);
        else Field(field, parsed);
    }

    [Fact]
    public void The_first_invalid_member_wins()
    {
        Field("kind", P("trip", -1, "X", sort: "bad"));
        Field("sort", P("all", -1, "X", sort: "bad"));
        Field("cityKey", P("all", -1, "X"));
        Field("who", P("all", City, "X", near: true));
        Field("near", P("all", City, near: true, limit: 0));
        Field("from", P("all", City, from: "x", to: "y", limit: 0));
        Field("limit", P("all", City, limit: 0, cursor: "garbage"));
    }

    [Fact]
    public void Who_rides_on_every_mixed_shape()
        => Assert.Equal(JoinGenders.Women, P("all", City, JoinGenders.Women, from: "2026-12-10", to: "2026-12-12").Query!.Who);
}
