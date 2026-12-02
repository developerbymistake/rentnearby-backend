using System.Reflection;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Outings.Feed;

// The signed keyset cursor (version byte + depth + HMAC) and the feed query parser: a forged or altered cursor is a 400, the
// plain k1 form is not accepted by the outing lists, there is no offset anywhere.
public class FeedCursorTests
{
    private static readonly DateTime At = new(2026, 12, 2, 6, 15, 0, DateTimeKind.Utc);
    private static readonly Guid Id = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");

    [Fact]
    public void Signed_cursor_round_trips_position_and_depth()
    {
        var cursor = KeysetCursor.Sign(At, Id, 3);
        Assert.True(KeysetCursor.TryRead(cursor, out var at, out var id, out var depth));
        Assert.Equal(At, at);
        Assert.Equal(DateTimeKind.Utc, at.Kind);
        Assert.Equal(Id, id);
        Assert.Equal(3, depth);
    }

    [Fact]
    public void Every_single_changed_character_is_refused()
    {
        var cursor = KeysetCursor.Sign(At, Id, 2);
        for (var i = 0; i < cursor.Length; i++)
        {
            var c = cursor[i] == 'A' ? 'B' : 'A';
            var forged = cursor[..i] + c + cursor[(i + 1)..];
            Assert.False(KeysetCursor.TryRead(forged, out _, out _, out _));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-cursor")]
    [InlineData("!!!!")]
    public void Garbage_is_refused(string? cursor) => Assert.False(KeysetCursor.TryRead(cursor, out _, out _, out _));

    [Fact]
    public void The_plain_k1_cursor_is_not_a_signed_cursor()
    {
        var plain = KeysetCursor.Encode(At, Id);
        Assert.False(KeysetCursor.TryRead(plain, out _, out _, out _));
        Assert.True(KeysetCursor.TryDecode(plain, out _, out _));
    }

    [Fact]
    public void Depth_is_clamped_to_one_byte()
    {
        Assert.True(KeysetCursor.TryRead(KeysetCursor.Sign(At, Id, 0), out _, out _, out var low));
        Assert.Equal(1, low);
        Assert.True(KeysetCursor.TryRead(KeysetCursor.Sign(At, Id, 10_000), out _, out _, out var high));
        Assert.Equal(KeysetCursor.MaxDepth, high);
    }

    [Fact]
    public void A_short_key_is_refused()
        => Assert.Throws<ArgumentException>(() => KeysetCursor.UseKey(new byte[KeysetCursor.MinKeyBytes - 1]));

    [Fact]
    public void Parse_answers_a_bad_cursor_as_bad_cursor()
    {
        var parsed = TripFeedHandlers.Parse("plan", null, null, null, "forged", null);
        Assert.True(parsed.BadCursor);
        Assert.Null(parsed.Query);
    }

    [Fact]
    public void Parse_reads_a_signed_cursor_with_its_depth()
    {
        var cursor = KeysetCursor.Sign(At, Id, 4);
        var parsed = TripFeedHandlers.Parse("plan", null, null, null, cursor, null);
        Assert.Equal(4, parsed.Query!.Cursor!.Depth);
        Assert.Equal(cursor, parsed.Query.CursorText);
        Assert.Equal(OutingLimits.PageDefault, parsed.Query.Limit);
    }

    [Theory]
    [InlineData("trip", null, null, false, null, "kind")]
    [InlineData("event", null, null, false, null, "cityKey")]
    [InlineData("plan", null, null, true, null, "cityKey")]
    [InlineData("plan", 0L, null, false, null, "cityKey")]
    [InlineData("plan", null, "women", false, null, "who")]
    [InlineData("plan", null, null, false, 0, "limit")]
    [InlineData("plan", null, null, false, 51, "limit")]
    public void Parse_names_the_first_bad_field(string kind, long? cityKey, string? who, bool near, int? limit, string field)
        => Assert.Equal(field, TripFeedHandlers.Parse(kind, cityKey, who, near, null, limit).Field);

    [Fact]
    public void Parse_defaults_to_plans_and_keeps_the_who_code()
    {
        var q = TripFeedHandlers.Parse(null, null, JoinGenders.Women, null, null, null).Query!;
        Assert.Equal(OutingKinds.Plan, q.Kind);
        Assert.Equal(JoinGenders.Women, q.Who);
        Assert.False(q.Near);
    }

    [Fact]
    public void The_feed_route_has_no_offset_and_no_text_search()
    {
        var names = typeof(TripFeedHandlers).GetMethod(nameof(TripFeedHandlers.Feed), BindingFlags.Public | BindingFlags.Static)!
            .GetParameters().Select(p => p.Name).ToList();
        Assert.DoesNotContain("offset", names);
        Assert.DoesNotContain("page", names);
        Assert.DoesNotContain("q", names);
        Assert.Contains("cursor", names);
    }
}
