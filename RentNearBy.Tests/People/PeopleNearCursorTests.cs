using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.People;

// The People Near You grid cursor with no database: the real PeopleReader over a context that is never opened and a
// district pool served from memory. A forged cursor is 400 "cursor" before any statement; a signed pair round-trips.
public class PeopleNearCursorTests
{
    private static readonly Guid District = Guid.NewGuid();
    private static readonly DateTime At = new(2026, 12, 1, 9, 30, 15, DateTimeKind.Utc);
    private static readonly DateTime Day = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Id = Guid.NewGuid();

    private sealed class Scene : IAsyncDisposable
    {
        public QueryCounter Counter { get; } = new();
        public FeedCacheTests.MemoryStore Store { get; } = new();
        public int PoolContexts;
        public ApplicationDbContext Context { get; }
        public PeopleReader Reader { get; }

        public Scene()
        {
            var key = OutingFeedKeys.PeoplePool(OutingFeedKeys.PeopleDistrictScope(District));
            Store.Values[key] = new FeedIdPage([], null).Serialize();
            Context = NewContext();
            var cache = new OutingFeedCache(Store, new OutingMetrics(), NullLogger<OutingFeedCache>.Instance);
            var scopes = FeedKit.Scopes(() =>
            {
                Interlocked.Increment(ref PoolContexts);
                return NewContext();
            });
            Reader = new PeopleReader(Context, scopes, cache, new FeedKit.Catalog(), new PlusPlans(new FeedKit.Payment(true)), TimeProvider.System);
        }

        private ApplicationDbContext NewContext() => new(QueryCounterExtensions.CountingOptions("Host=localhost;Database=design_only", Counter));

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static string Pair(DateTime at, Guid atId, DateTime day, Guid dayId, int depth)
        => KeysetCursor.Sign(at, atId, depth) + "." + KeysetCursor.Sign(day, dayId, depth);

    private static string Altered(string cursor, int index) => cursor[..index] + (cursor[index] == 'A' ? 'B' : 'A') + cursor[(index + 1)..];

    public static TheoryData<string, string> Forged => new()
    {
        { "not a cursor", "not-a-cursor" },
        { "empty parts", "." },
        { "plain k1 cursor", KeysetCursor.Encode(At, Id) },
        { "one signed part", KeysetCursor.Sign(At, Id, 2) },
        { "one signed part, page 6", KeysetCursor.Sign(At, Id, OutingLimits.PeopleNearCachedPages + 1) },
        { "page 1", Pair(At, Id, Day, Id, 1) },
        { "page 6", Pair(At, Id, Day, Id, OutingLimits.PeopleNearCachedPages + 1) },
        { "last page of the cursor byte", Pair(At, Id, Day, Id, KeysetCursor.MaxDepth) },
        { "two ids", Pair(At, Id, Day, Guid.NewGuid(), 2) },
        { "two depths", KeysetCursor.Sign(At, Id, 2) + "." + KeysetCursor.Sign(Day, Id, 3) },
        { "two depths, time part deeper", KeysetCursor.Sign(At, Id, 3) + "." + KeysetCursor.Sign(Day, Id, 2) },
        { "a day with hours", Pair(At, Id, Day.AddHours(3), Id, 2) },
        { "a day with one tick", Pair(At, Id, Day.AddTicks(1), Id, 2) },
        { "three parts", Pair(At, Id, Day, Id, 2) + "." + KeysetCursor.Sign(Day, Id, 2) },
        { "missing day part", KeysetCursor.Sign(At, Id, 2) + "." },
        { "missing time part", "." + KeysetCursor.Sign(Day, Id, 2) },
        { "one altered character in the day part", Altered(Pair(At, Id, Day, Id, 2), Pair(At, Id, Day, Id, 2).Length - 1) },
        { "one altered character in the time part", Altered(Pair(At, Id, Day, Id, 2), 3) },
        { "parts of two cursors", Pair(At, Id, Day, Id, 2).Split('.')[0] + "." + Pair(At.AddHours(1), Guid.NewGuid(), Day, Guid.NewGuid(), 2).Split('.')[1] },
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
        Assert.Equal(0, scene.Counter.Count);
        Assert.Equal(0, scene.PoolContexts);
        Assert.Equal(0, scene.Store.Reads);
    }

    // The same reader accepts the honest forms, so the refusals above come from the cursor and not from the scene.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(OutingLimits.PeopleNearCachedPages)]
    public async Task No_cursor_and_a_signed_pair_of_page_2_to_the_last_cached_page_are_accepted(int depth)
    {
        var cursor = depth == 0 ? null : PeopleReader.NearCursor(new PeopleReader.NearAnchor(DateOnly.FromDateTime(Day), At, Id), depth);
        await using var scene = new Scene();
        var outcome = await scene.Reader.NearPageAsync(PeopleLimits.Viewer(Guid.NewGuid(), PeopleLimits.AllOn), District, cursor, 20,
            TestContext.Current.CancellationToken);

        Assert.Null(outcome.ErrorType);
        Assert.NotNull(outcome.Value);
        Assert.Empty(outcome.Value.Items);
        Assert.Null(outcome.Value.NextCursor);
        Assert.Equal(0, scene.Counter.Count);
        Assert.Equal(0, scene.PoolContexts);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(OutingLimits.PeopleNearCachedPages)]
    public void A_signed_pair_round_trips_to_the_same_day_time_id_and_depth(int depth)
    {
        var anchor = new PeopleReader.NearAnchor(DateOnly.FromDateTime(Day), At, Id);
        var cursor = PeopleReader.NearCursor(anchor, depth);

        Assert.Equal(Pair(At, Id, Day, Id, depth), cursor);
        Assert.True(PeopleReader.TryReadNearCursor(cursor, out var read, out var readDepth));
        Assert.Equal(anchor, read);
        Assert.Equal(At.Ticks, read.At.Ticks);
        Assert.Equal(new DateOnly(2026, 12, 1), read.Day);
        Assert.Equal(Id, read.UserId);
        Assert.Equal(depth, readDepth);
    }

    // A person who was never active has no activity day: the day part carries no date and reads back as none.
    [Fact]
    public void A_signed_pair_of_a_never_active_person_round_trips_with_no_day()
    {
        var anchor = new PeopleReader.NearAnchor(null, At, Id);
        var cursor = PeopleReader.NearCursor(anchor, 2);

        Assert.True(PeopleReader.TryReadNearCursor(cursor, out var read, out var depth));
        Assert.Null(read.Day);
        Assert.Equal(anchor, read);
        Assert.Equal(2, depth);
    }

    [Fact]
    public void The_reader_alone_refuses_two_ids_two_depths_a_day_with_hours_three_parts_and_an_altered_character()
    {
        var good = Pair(At, Id, Day, Id, 2);
        foreach (var cursor in new[]
                 {
                     Pair(At, Id, Day, Guid.NewGuid(), 2), KeysetCursor.Sign(At, Id, 2) + "." + KeysetCursor.Sign(Day, Id, 3),
                     Pair(At, Id, Day.AddHours(3), Id, 2), good + "." + KeysetCursor.Sign(Day, Id, 2), Altered(good, good.Length - 1),
                     Altered(good, 3), KeysetCursor.Sign(At, Id, 2), "." + KeysetCursor.Sign(Day, Id, 2), KeysetCursor.Sign(At, Id, 2) + ".",
                 })
            Assert.False(PeopleReader.TryReadNearCursor(cursor, out _, out _), cursor);
    }
}
