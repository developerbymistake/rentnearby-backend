using RentNearBy.Core.Models.Paging;

namespace RentNearBy.Tests.Paging;

public class ListPagingTests
{
    private const string List = "test:1";

    // Order: Major descending, then id in the Postgres order.
    private sealed record Row(long Major, Guid Id);

    private static List<Row> Sorted(IEnumerable<Row> rows)
        => rows.OrderByDescending(r => r.Major).ThenBy(r => r.Id, Comparer<Guid>.Create(TripExpenseEngine.CompareIds)).ToList();

    private static List<Row> Rows(int count, Func<int, long>? major = null)
        => Sorted(Enumerable.Range(0, count).Select(i => new Row(major?.Invoke(i) ?? count - i, Guid.NewGuid())));

    private static (long, long, Guid) Key(Row r) => (r.Major, 0, r.Id);

    private static bool IsAfter(Row r, ListPaging.Position p)
        => r.Major < p.Major || (r.Major == p.Major && TripExpenseEngine.CompareIds(r.Id, p.Id) > 0);

    private static ListPaging.Position? Parse(string? cursor)
    {
        Assert.True(ListPaging.TryParse(cursor, List, out var after));
        return after;
    }

    // The database stand-in: the rows after the cursor, LIMIT size + 1.
    private static List<Row> Query(List<Row> all, ListPaging.Position? after, int size)
        => all.Where(r => after is null || IsAfter(r, after)).Take(size + 1).ToList();

    private static List<Row> Walk(Func<ListPaging.Position?, (IReadOnlyList<Row> Items, string? Next)> page)
    {
        var seen = new List<Row>();
        string? cursor = null;
        for (var i = 0; i < 1000; i++)
        {
            var (items, next) = page(Parse(cursor));
            seen.AddRange(items);
            if (next is null) return seen;
            cursor = next;
        }
        throw new InvalidOperationException("The walk did not end.");
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(7, 7)]
    [InlineData(20, 20)]
    [InlineData(500, 20)]
    public void Size_IsClampedToTheFixedPage(int? asked, int size) => Assert.Equal(size, ListPaging.Size(asked));

    [Fact]
    public void ReadKey_IsPerListAndUser()
    {
        var user = Guid.NewGuid();
        Assert.Equal($"list:jobs:{user}", ListPaging.ReadKey("jobs", user));
    }

    [Fact]
    public void TryParse_NoCursor_IsTheFirstPage_AndAForeignCursorIsRefused()
    {
        Assert.Null(Parse(null));
        Assert.Null(Parse(""));
        var other = KeysetCursor.SignList("test:2", 1, 0, Guid.NewGuid(), 2);
        Assert.False(ListPaging.TryParse(other, List, out var after));
        Assert.Null(after);
        Assert.False(ListPaging.TryParse("garbage", List, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public void FromQuery_NoMoreRows_NoCursor(int count)
    {
        var page = ListPaging.FromQuery(Query(Rows(count), null, 20), 20, null, List, Key, r => r);
        Assert.Equal(count, page.Items.Count);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public void FromQuery_OneRowMore_CursorIsTheLastRowShown()
    {
        var all = Rows(21);
        var page = ListPaging.FromQuery(Query(all, null, 20), 20, null, List, Key, r => r);
        Assert.Equal(20, page.Items.Count);
        var after = Parse(page.NextCursor)!;
        Assert.Equal((all[19].Major, all[19].Id, 2), (after.Major, after.Id, after.Depth));
    }

    [Fact]
    public void FromQuery_45Rows_WalkToTheEnd_WithEqualKeysAcrossThePageEdges()
    {
        var all = Rows(45, i => i / 15);
        var seen = Walk(after =>
        {
            var page = ListPaging.FromQuery(Query(all, after, 20), 20, after, List, Key, r => r);
            return (page.Items, page.NextCursor);
        });
        Assert.Equal(all, seen);
    }

    [Fact]
    public void ByKey_45Rows_WalkToTheEnd_WithEqualKeys()
    {
        var all = Rows(45, i => i / 15);
        var seen = Walk(after =>
        {
            var page = ListPaging.ByKey(all, 20, after, List, Key, IsAfter);
            return (page.Items, page.NextCursor);
        });
        Assert.Equal(all, seen);
    }

    // A null activity day is written as 0: it sorts last and pages like any other value.
    [Fact]
    public void ByKey_NullDaysSortLast_AndPage()
    {
        var all = Rows(45, i => i < 5 ? 739000 + i : 0);
        var seen = Walk(after =>
        {
            var page = ListPaging.ByKey(all, 20, after, List, Key, IsAfter);
            return (page.Items, page.NextCursor);
        });
        Assert.Equal(all, seen);
        Assert.All(seen.Skip(5), r => Assert.Equal(0, r.Major));
    }

    [Fact]
    public void ByKey_ARebuiltList_ContinuesAfterTheKey_EvenWhenThatRowIsGone()
    {
        var all = Rows(45);
        var first = ListPaging.ByKey(all, 20, null, List, Key, IsAfter);
        var rebuilt = Sorted(all.Where(r => r != all[19] && r != all[3]).Append(new Row(1000, Guid.NewGuid())));
        var second = ListPaging.ByKey(rebuilt, 20, Parse(first.NextCursor), List, Key, IsAfter);
        Assert.Equal(all.Skip(20).Take(20), second.Items);
    }

    [Fact]
    public void ByKey_CursorPastTheEnd_IsAnEmptyLastPage()
    {
        var all = Rows(25);
        var first = ListPaging.ByKey(all, 20, null, List, Key, IsAfter);
        var second = ListPaging.ByKey(all.Take(10).ToList(), 20, Parse(first.NextCursor), List, Key, IsAfter);
        Assert.Empty(second.Items);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public void ByAnchor_45Rows_WalkToTheEnd()
    {
        var all = Rows(45);
        var seen = Walk(after =>
        {
            var page = ListPaging.ByAnchor(all, 20, after, List, r => r.Id);
            return (page.Items, page.NextCursor);
        });
        Assert.Equal(all, seen);
    }

    private static (List<Row> All, ListPaging.Position After) FirstAnchorPage()
    {
        var all = Rows(45);
        var first = ListPaging.ByAnchor(all, 20, null, List, r => r.Id);
        return (all, Parse(first.NextCursor)!);
    }

    [Fact]
    public void ByAnchor_AnchorMovedDown_ContinuesAtTheSavedIndex_NeverSkips()
    {
        var (all, after) = FirstAnchorPage();
        var changed = all.ToList();
        var anchor = changed[19];
        changed.RemoveAt(19);
        changed.Insert(30, anchor);
        var next = ListPaging.ByAnchor(changed, 20, after, List, r => r.Id);
        Assert.Equal(changed.Skip(19).Take(20), next.Items);
        // The row that slid into the anchor's old place is the first of the next page.
        Assert.Equal(all[20], next.Items[0]);
    }

    [Fact]
    public void ByAnchor_AnchorMovedUp_ContinuesAfterIt_RepeatsAndNeverSkips()
    {
        var (all, after) = FirstAnchorPage();
        var changed = all.ToList();
        var anchor = changed[19];
        changed.RemoveAt(19);
        changed.Insert(10, anchor);
        var next = ListPaging.ByAnchor(changed, 20, after, List, r => r.Id);
        Assert.Equal(changed.Skip(11).Take(20), next.Items);
    }

    [Fact]
    public void ByAnchor_RowsAddedAbove_RepeatsAndNeverSkips()
    {
        var (all, after) = FirstAnchorPage();
        var changed = Rows(3).Concat(all).ToList();
        var next = ListPaging.ByAnchor(changed, 20, after, List, r => r.Id);
        Assert.Equal(changed.Skip(19).Take(20), next.Items);
        Assert.Contains(all[20], next.Items);
    }

    [Fact]
    public void ByAnchor_AnchorGone_ContinuesAtTheSavedIndex()
    {
        var (all, after) = FirstAnchorPage();
        var changed = all.Where(r => r != all[19]).ToList();
        var next = ListPaging.ByAnchor(changed, 20, after, List, r => r.Id);
        Assert.Equal(all.Skip(20).Take(20), next.Items);
    }

    [Fact]
    public void ByAnchor_ListShrankBelowTheCursor_IsAnEmptyLastPage()
    {
        var (_, after) = FirstAnchorPage();
        var next = ListPaging.ByAnchor(Rows(5), 20, after, List, r => r.Id);
        Assert.Empty(next.Items);
        Assert.Null(next.NextCursor);
    }

    [Fact]
    public void DepthBeyond255_StillPages()
    {
        var all = Rows(600);
        var depth = 0;
        var seen = Walk(after =>
        {
            depth = after?.Depth ?? 1;
            var page = ListPaging.ByKey(all, 2, after, List, Key, IsAfter);
            return (page.Items, page.NextCursor);
        });
        Assert.Equal(all, seen);
        Assert.Equal(255, depth);
    }
}
