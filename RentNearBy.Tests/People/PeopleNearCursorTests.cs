using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Paging;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.People;

// The cursors of the people lists with no database: the real PeopleReader over a context that is never opened. A forged
// cursor is 400 "cursor" and a locked viewer's cursor is PlusRequired, both before any statement; a signed one is taken at
// any depth.
public class PeopleNearCursorTests
{
    private static readonly Guid District = Guid.NewGuid();
    private static readonly DateTime At = new(2026, 12, 1, 9, 30, 15, DateTimeKind.Utc);
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly long Day = new DateOnly(2026, 12, 1).DayNumber;

    private sealed class Scene : IAsyncDisposable
    {
        public QueryCounter Counter { get; } = new();
        public FeedCacheTests.MemoryStore Store { get; } = new();
        public int PoolContexts;
        public ApplicationDbContext Context { get; }
        public RankedListCache Ranked { get; }
        public PeopleReader Reader { get; }

        public Scene()
        {
            Context = NewContext();
            var cache = new OutingFeedCache(Store, new OutingMetrics(), NullLogger<OutingFeedCache>.Instance);
            var scopes = FeedKit.Scopes(() =>
            {
                Interlocked.Increment(ref PoolContexts);
                return NewContext();
            });
            Ranked = new RankedListCache(scopes, NullLogger<RankedListCache>.Instance);
            Reader = new PeopleReader(Context, scopes, cache, Ranked, new FeedKit.Catalog(), new PlusPlans(new FeedKit.Payment(true)),
                TimeProvider.System, NullLogger<PeopleReader>.Instance);
        }

        private ApplicationDbContext NewContext() => new(QueryCounterExtensions.CountingOptions("Host=localhost;Database=design_only", Counter));

        // The district's ranked list already built (empty).
        public Task EmptyDistrictAsync()
            => Ranked.GetAsync(PeopleReader.NearScope(District), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1),
                (_, _) => Task.FromResult(new List<PeopleReader.NearRank>()));

        public void AssertNothingRead()
        {
            Assert.Equal(0, Counter.Count);
            Assert.Equal(0, PoolContexts);
            Assert.Equal(0, Store.Reads);
        }

        public ValueTask DisposeAsync()
        {
            Ranked.Dispose();
            return Context.DisposeAsync();
        }
    }

    private static string Good(int depth = 2) => KeysetCursor.SignList(PeopleReader.NearScope(District), Day, At.Ticks, Id, depth);

    private static string Altered(string cursor, int index) => cursor[..index] + (cursor[index] == 'A' ? 'B' : 'A') + cursor[(index + 1)..];

    public static TheoryData<string, string> Forged => new()
    {
        { "not a cursor", "not-a-cursor" },
        { "a dot", "." },
        { "plain k1 cursor", KeysetCursor.Encode(At, Id) },
        { "the old signed form", KeysetCursor.Sign(At, Id, 2) },
        { "the old two part form", KeysetCursor.Sign(At, Id, 2) + "." + KeysetCursor.Sign(At.Date, Id, 2) },
        { "another district", KeysetCursor.SignList(PeopleReader.NearScope(Guid.NewGuid()), Day, At.Ticks, Id, 2) },
        { "another list", KeysetCursor.SignList("explore", Day, 0, Id, 2) },
        { "one altered character in the position", Altered(Good(), 3) },
        { "one altered character in the signature", Altered(Good(), 50) },
        { "cut short", Good()[..^4] },
        { "something appended", Good() + "AAAA" },
    };

    [Theory]
    [MemberData(nameof(Forged), DisableDiscoveryEnumeration = true)]
    public async Task A_forged_near_cursor_is_400_cursor_before_any_statement(string label, string cursor)
    {
        await using var scene = new Scene();
        var outcome = await scene.Reader.NearPageAsync(PeopleLimits.Viewer(Guid.NewGuid(), PeopleLimits.AllOn), District, cursor, 20,
            TestContext.Current.CancellationToken);

        Assert.True(outcome.Value is null, label);
        Assert.Equal(SocialErrorTypes.InvalidPlan, outcome.ErrorType);
        Assert.Equal("""{"field":"cursor"}""", JsonSerializer.Serialize(outcome.ErrorData));
        scene.AssertNothingRead();
    }

    // The same reader accepts the honest forms, so the refusals above come from the cursor and not from the scene. There is
    // no depth limit.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(1000)]
    public async Task No_cursor_and_a_signed_cursor_of_any_depth_are_accepted(int depth)
    {
        await using var scene = new Scene();
        await scene.EmptyDistrictAsync();
        var outcome = await scene.Reader.NearPageAsync(PeopleLimits.Viewer(Guid.NewGuid(), PeopleLimits.AllOn), District,
            depth == 0 ? null : Good(depth), 20, TestContext.Current.CancellationToken);

        Assert.Null(outcome.ErrorType);
        Assert.NotNull(outcome.Value);
        Assert.Empty(outcome.Value.Items);
        Assert.Null(outcome.Value.NextCursor);
        scene.AssertNothingRead();
    }

    [Fact]
    public async Task A_locked_viewer_with_a_cursor_is_plus_required_on_every_people_list_before_any_statement()
    {
        await using var scene = new Scene();
        var viewer = PeopleLimits.Viewer(Guid.NewGuid(), PeopleLimits.Free);
        var ct = TestContext.Current.CancellationToken;

        var near = await scene.Reader.NearPageAsync(viewer, District, Good(), 20, ct);
        var going = await scene.Reader.GoingAsync(viewer,
            new PeopleGoingQuery(210000001, null, null, PeopleSorts.Active, null, null, null, null) { Cursor = Good() }, ct);
        var explore = await scene.Reader.ExplorePageAsync(viewer, Good(), ct);
        // A locked viewer never learns whether his cursor was any good.
        var junk = await scene.Reader.ExplorePageAsync(viewer, "not-a-cursor", ct);

        foreach (var (type, data, feature) in new[]
                 {
                     (near.ErrorType, near.ErrorData, PlusFeatures.NearMe), (going.ErrorType, going.ErrorData, PlusFeatures.PeopleSearch),
                     (explore.ErrorType, explore.ErrorData, PlusFeatures.PeopleSearch), (junk.ErrorType, junk.ErrorData, PlusFeatures.PeopleSearch),
                 })
        {
            Assert.Equal(SocialErrorTypes.PlusRequired, type);
            Assert.Contains(feature, JsonSerializer.Serialize(data));
        }
        scene.AssertNothingRead();
    }

    [Fact]
    public async Task A_forged_going_or_explore_cursor_of_an_open_viewer_is_400_cursor_before_any_statement()
    {
        await using var scene = new Scene();
        var viewer = PeopleLimits.Viewer(Guid.NewGuid(), PeopleLimits.AllOn, eventCity: 210000001);
        var ct = TestContext.Current.CancellationToken;
        var plain = new PeopleGoingQuery(210000001, null, null, PeopleSorts.Active, null, null, null, null);
        var cursorOfPlain = KeysetCursor.SignList(PeopleReader.GoingScope(plain, null), Day, 0, Id, 2);

        foreach (var query in new[]
                 {
                     plain with { Cursor = "not-a-cursor" },
                     plain with { Cursor = Good() },
                     plain with { CityKey = 210000002, Cursor = cursorOfPlain },
                     plain with { Gender = PeopleGenders.Female, Cursor = cursorOfPlain },
                     plain with { From = new DateOnly(2026, 12, 10), To = new DateOnly(2026, 12, 12), Cursor = cursorOfPlain },
                     plain with { Sort = PeopleSorts.Distance, Cursor = cursorOfPlain },
                 })
        {
            var outcome = await scene.Reader.GoingAsync(viewer, query, ct);
            Assert.Equal(SocialErrorTypes.InvalidPlan, outcome.ErrorType);
            Assert.Equal("""{"field":"cursor"}""", JsonSerializer.Serialize(outcome.ErrorData));
        }
        foreach (var cursor in new[] { "not-a-cursor", Good(), cursorOfPlain })
        {
            var outcome = await scene.Reader.ExplorePageAsync(viewer, cursor, ct);
            Assert.Equal(SocialErrorTypes.InvalidPlan, outcome.ErrorType);
            Assert.Equal("""{"field":"cursor"}""", JsonSerializer.Serialize(outcome.ErrorData));
        }
        scene.AssertNothingRead();
    }
}
