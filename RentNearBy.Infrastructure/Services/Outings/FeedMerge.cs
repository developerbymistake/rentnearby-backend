namespace RentNearBy.Infrastructure.Services.Outings;

public enum FeedOrder
{
    Newest,
    Soonest,
    Popular,
}

// One row's place in a list. Members is used by the Popular order only.
public readonly record struct FeedRank(long Ticks, Guid Id, int Members)
{
    // Negative = a is listed before b. Guid.CompareTo orders like the uuid type of the database.
    public static int Compare(FeedOrder order, FeedRank a, FeedRank b)
    {
        switch (order)
        {
            case FeedOrder.Newest:
                return Descending(a, b);
            case FeedOrder.Soonest:
                return -Descending(a, b);
            default:
                if (a.Members != b.Members) return b.Members.CompareTo(a.Members);
                return a.Members > 0 ? -Descending(a, b) : Descending(a, b);
        }
    }

    private static int Descending(FeedRank a, FeedRank b)
        => a.Ticks != b.Ticks ? b.Ticks.CompareTo(a.Ticks) : b.Id.CompareTo(a.Id);
}

// Cursor: a plain signed cursor, or "m1~page~position" when the shared page and the viewer's position differ.
public static class FeedMerge
{
    public const string Wrapper = "m1";
    public const char Separator = '~';

    public static string Wrap(string sharedCursor, string position) => $"{Wrapper}{Separator}{sharedCursor}{Separator}{position}";

    // False = not a wrapper (a plain cursor, or garbage the plain reader refuses). The parts are signed cursors of their own.
    public static bool TrySplit(string cursor, out string sharedCursor, out string position)
    {
        sharedCursor = string.Empty;
        position = string.Empty;
        var parts = cursor.Split(Separator);
        if (parts.Length != 3 || parts[0] != Wrapper || parts[2].Length == 0) return false;
        sharedCursor = parts[1];
        position = parts[2];
        return true;
    }

    public static async Task<FeedIdPage> MergeAsync(
        FeedOrder order, FeedRank? position, string sharedCursor, FeedIdPage first, IReadOnlyList<FeedRank> personal, int limit,
        Func<string, Task<FeedIdPage>> next, Func<FeedRank, string> sign)
    {
        var from = position;
        var pageCursor = sharedCursor;
        var page = first;
        var shared = After(order, page, from);
        var readMore = true;
        var ids = new List<Guid>(limit);
        // A cached public page can still hold a row that became one of the viewer's own rows since: the shared place wins.
        var inShared = new HashSet<Guid>(page.Ids);
        var morePersonal = personal.Count > limit;
        int i = 0, j = 0;
        void SkipShared()
        {
            while (j < personal.Count && inShared.Contains(personal[j].Id)) j++;
        }

        while (ids.Count < limit)
        {
            SkipShared();
            // The rows after the last one read are unknown: nothing behind them may be listed yet.
            if (morePersonal && j >= personal.Count) break;
            var hasShared = i < shared.Count;
            // Rows of the viewer behind the end of this shared page wait: the next shared page may hold rows before them.
            var ownFits = j < personal.Count
                          && (page.NextCursor is null || LastOf(page) is not { } floor || FeedRank.Compare(order, personal[j], floor) <= 0);
            if (ownFits && (!hasShared || FeedRank.Compare(order, personal[j], shared[i]) < 0))
            {
                position = personal[j];
                ids.Add(personal[j++].Id);
            }
            else if (hasShared)
            {
                position = shared[i];
                ids.Add(shared[i++].Id);
            }
            else if (page.NextCursor is { } following && readMore)
            {
                readMore = false;
                pageCursor = following;
                page = await next(following);
                shared = After(order, page, position).Where(r => !ids.Contains(r.Id)).ToList();
                inShared.UnionWith(page.Ids);
                i = 0;
            }
            else
            {
                break;
            }
        }

        SkipShared();
        var sharedLeft = i < shared.Count || page.NextCursor is not null;
        if (!sharedLeft && j >= personal.Count && !morePersonal) return new FeedIdPage(ids, null);
        // Nothing to say the viewer is anywhere yet: the page limit is 0 or both lists came back empty.
        if (position is not { } at) return new FeedIdPage(ids, page.NextCursor);
        var usedUp = i >= shared.Count;
        if (usedUp && page.NextCursor is not null && LastOf(page) is { } last && at == last) return new FeedIdPage(ids, page.NextCursor);
        var resume = usedUp ? page.NextCursor ?? pageCursor : pageCursor;
        return new FeedIdPage(ids, Wrap(resume, sign(at)));
    }

    private static FeedRank RankAt(FeedIdPage page, int index)
        => new(page.Keys![index].Ticks, page.Ids[index], page.Keys[index].Members);

    private static FeedRank? LastOf(FeedIdPage page) => page.Ids.Count == 0 ? null : RankAt(page, page.Ids.Count - 1);

    private static List<FeedRank> After(FeedOrder order, FeedIdPage page, FeedRank? position)
    {
        if (page.Ids.Count > 0 && page.Keys is null) throw new InvalidOperationException("A feed page without sort keys.");
        var rows = new List<FeedRank>(page.Ids.Count);
        for (var k = 0; k < page.Ids.Count; k++) // batch-loop: one id page
        {
            var rank = RankAt(page, k);
            if (position is not { } at || FeedRank.Compare(order, rank, at) > 0) rows.Add(rank);
        }
        return rows;
    }
}
