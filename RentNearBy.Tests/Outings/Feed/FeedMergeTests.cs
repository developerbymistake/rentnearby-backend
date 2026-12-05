using RentNearBy.Core.Models.Paging;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Feed;

public class FeedMergeTests
{
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    private static FeedRank Rank(int n, int members = 0) => new(1000 + n, Id(n), members);

    private static List<FeedRank> Ordered(FeedOrder order, IEnumerable<FeedRank> rows)
    {
        var list = rows.ToList();
        list.Sort((a, b) => FeedRank.Compare(order, a, b));
        return list;
    }

    private static FeedIdPage Page(IReadOnlyList<FeedRank> rows, string? next)
        => new(rows.Select(r => r.Id).ToList(), next) { Keys = rows.Select(r => new FeedSortKey(r.Ticks, r.Members)).ToList() };

    // Cursors of the fake: "c{n}" = the public rows after row n, "p{n}" = the viewer's position at row n.
    private static async Task<List<Guid>> WalkAsync(FeedOrder order, List<FeedRank> shared, List<FeedRank> mine, int limit)
    {
        var all = shared.Concat(mine).DistinctBy(r => r.Id).ToDictionary(r => r.Id);
        FeedIdPage Shared(string cursor)
        {
            var rows = cursor.Length == 0 ? shared : shared.Where(r => FeedRank.Compare(order, r, all[Id(int.Parse(cursor[1..]))]) > 0).ToList();
            var take = rows.Take(limit).ToList();
            return Page(take, rows.Count > limit ? "c" + take[^1].Id.ToByteArray()[0] : null);
        }

        var seen = new List<Guid>();
        string? cursor = string.Empty;
        for (var request = 0; request < 100 && cursor is not null; request++)
        {
            var pageCursor = cursor;
            FeedRank? position = null;
            if (FeedMerge.TrySplit(cursor, out var sharedPart, out var at))
            {
                pageCursor = sharedPart;
                position = all[Id(int.Parse(at[1..]))];
            }
            else if (cursor.Length > 0)
            {
                position = all[Id(int.Parse(cursor[1..]))];
            }
            var after = mine.Where(r => position is not { } p || FeedRank.Compare(order, r, p) > 0).Take(limit + 1).ToList();
            var answer = await FeedMerge.MergeAsync(order, position, pageCursor, Shared(pageCursor), after, limit,
                c => Task.FromResult(Shared(c)), r => "p" + r.Id.ToByteArray()[0]);
            Assert.True(answer.Ids.Count <= limit);
            seen.AddRange(answer.Ids);
            cursor = answer.NextCursor;
        }
        Assert.Null(cursor);
        return seen;
    }

    [Theory]
    [InlineData(FeedOrder.Newest)]
    [InlineData(FeedOrder.Soonest)]
    [InlineData(FeedOrder.Popular)]
    public async Task Every_row_comes_exactly_once_in_list_order_for_any_split_and_page_size(FeedOrder order)
    {
        var random = new Random(7);
        for (var round = 0; round < 200; round++)
        {
            var rows = Enumerable.Range(1, random.Next(1, 18))
                .Select(n => Rank(n, order == FeedOrder.Popular ? random.Next(0, 3) : 0)).ToList();
            var share = random.NextDouble();
            var shared = Ordered(order, rows.Where(_ => random.NextDouble() < share));
            var mine = Ordered(order, rows.Where(r => shared.All(s => s.Id != r.Id)));
            var limit = random.Next(1, 6);
            Assert.Equal(Ordered(order, rows).Select(r => r.Id), await WalkAsync(order, shared, mine, limit));
        }
    }

    [Theory]
    [InlineData(FeedOrder.Newest)]
    [InlineData(FeedOrder.Soonest)]
    [InlineData(FeedOrder.Popular)]
    public async Task A_row_in_both_sources_comes_once(FeedOrder order)
    {
        var random = new Random(11);
        for (var round = 0; round < 300; round++)
        {
            var rows = Enumerable.Range(1, random.Next(1, 18))
                .Select(n => Rank(n, order == FeedOrder.Popular ? random.Next(0, 3) : 0)).ToList();
            var side = rows.ToDictionary(r => r.Id, _ => random.Next(3));
            var shared = Ordered(order, rows.Where(r => side[r.Id] != 1));
            var mine = Ordered(order, rows.Where(r => side[r.Id] != 0));
            var limit = random.Next(1, 6);
            Assert.Equal(Ordered(order, rows).Select(r => r.Id), await WalkAsync(order, shared, mine, limit));
        }
    }

    [Fact]
    public async Task A_shared_page_refreshed_wholly_before_the_position_makes_a_short_page_never_a_repeat()
    {
        var position = Rank(10);
        var stale = Page([Rank(3), Rank(2)], "c-next");
        var answer = await FeedMerge.MergeAsync(FeedOrder.Soonest, position, "c-page", stale, [], 2,
            _ => Task.FromResult(Page([Rank(8), Rank(9)], "c-after")), _ => "p10");
        Assert.Empty(answer.Ids);
        Assert.Equal(FeedMerge.Wrap("c-after", "p10"), answer.NextCursor);
    }

    [Fact]
    public async Task Without_rows_of_the_viewer_a_full_public_page_keeps_its_own_cursor()
    {
        var answer = await FeedMerge.MergeAsync(FeedOrder.Soonest, null, "", Page([Rank(1), Rank(2)], "c2"), [], 2,
            _ => throw new InvalidOperationException("no second read"), _ => "p");
        Assert.Equal(new[] { Id(1), Id(2) }, answer.Ids);
        Assert.Equal("c2", answer.NextCursor);
    }

    [Fact]
    public void The_wrapper_is_three_parts_and_a_plain_cursor_is_not_one()
    {
        Assert.True(FeedMerge.TrySplit("m1~~abc", out var shared, out var position));
        Assert.Equal(("", "abc"), (shared, position));
        Assert.True(FeedMerge.TrySplit(FeedMerge.Wrap("x", "y"), out shared, out position));
        Assert.Equal(("x", "y"), (shared, position));
        foreach (var other in new[] { "abc", "m1~x~", "m2~x~y", "m1~x", "m1~x~y~z", "" })
            Assert.False(FeedMerge.TrySplit(other, out _, out _), other);
    }

    [Fact]
    public void A_forged_wrapper_part_is_refused()
    {
        Assert.False(OutingFeedReader.TryReadCursors("m1~~nonsense", false, null, out _, out _, out _));
        Assert.False(OutingFeedReader.TryReadCursors("nonsense", false, null, out _, out _, out _));
        var signed = KeysetCursor.Sign(DateTime.UtcNow, Id(1), 2);
        Assert.True(OutingFeedReader.TryReadCursors(FeedMerge.Wrap("", signed), false, null, out var page, out var text, out var position));
        Assert.Null(page);
        Assert.Null(text);
        Assert.Equal(Id(1), position!.Id);
        Assert.False(OutingFeedReader.TryReadCursors(FeedMerge.Wrap("junk", signed), false, null, out _, out _, out _));
    }

    // The database orders uuid by its bytes as written; Guid.CompareTo must agree or a page edge would lose a row.
    [Fact]
    public void Guid_order_is_the_order_of_the_text_form()
    {
        var random = new Random(3);
        for (var i = 0; i < 500; i++)
        {
            var (a, b) = (new byte[16], new byte[16]);
            random.NextBytes(a);
            random.NextBytes(b);
            var (x, y) = (new Guid(a), new Guid(b));
            Assert.Equal(Math.Sign(string.CompareOrdinal(x.ToString("N"), y.ToString("N"))), Math.Sign(x.CompareTo(y)));
        }
    }

    [Fact]
    public void An_id_page_keeps_its_sort_keys_and_a_keyless_page_stays_as_it_was()
    {
        var keyed = Page([Rank(1, 2), Rank(2)], "n");
        var read = FeedIdPage.Parse(keyed.Serialize())!;
        Assert.Equal(keyed.Ids, read.Ids);
        Assert.Equal(keyed.Keys, read.Keys);
        var plain = new FeedIdPage([Id(1)], null);
        Assert.Null(FeedIdPage.Parse(plain.Serialize())!.Keys);
        Assert.Null(FeedIdPage.Parse("n|" + Id(1).ToString("N") + ":1:0," + Id(2).ToString("N")));
        Assert.Null(FeedIdPage.Parse("n|" + Id(1).ToString("N") + ":x:0"));
    }
}
