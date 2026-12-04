using RentNearBy.Core.DTOs.Buddy;

namespace RentNearBy.Core.Models.Paging;

// The one paging helper of the lists (Buddy_resume/search_gap/PLAN_PAGING.md sections 0 and 2): 20 per page fixed here,
// no total cap, a cursor only when more rows exist, and the cursor is the position of the last row CONSUMED from the
// source (a row the caller drops afterwards is still consumed). A uuid tie compared in C# uses
// TripExpenseEngine.CompareIds (the Postgres order), never Guid.CompareTo.
public static class ListPaging
{
    public const int PageSize = 20;

    // Cursor reads of one list by one user per minute (reports, plan history, jobs, trip money).
    public const int ReadsPerMinute = 60;

    // The rate-limit key. kind is a constant ("reports", "jobs", ...), never a cursor scope.
    public static string ReadKey(string kind, Guid userId) => $"list:{kind}:{userId}";

    public static int Size(int? asked) => Math.Clamp(asked ?? PageSize, 1, PageSize);

    // Depth = the page number the cursor opens, clamped to 255: only for "cache this page?", never for the position.
    public sealed record Position(long Major, long Minor, Guid Id, int Depth);

    // No cursor = true with after null (the first page). A cursor that does not belong to this list = false (400).
    public static bool TryParse(string? cursor, string list, out Position? after)
    {
        after = null;
        if (string.IsNullOrEmpty(cursor)) return true;
        if (!KeysetCursor.TryReadList(cursor, list, out var major, out var minor, out var id, out var depth)) return false;
        after = new Position(major, minor, id, depth);
        return true;
    }

    // Keyset database query: rows are the ones after the cursor, read with LIMIT size + 1.
    public static PageDto<TOut> FromQuery<TRow, TOut>(
        IReadOnlyList<TRow> rows, int size, Position? after, string list,
        Func<TRow, (long Major, long Minor, Guid Id)> key, Func<TRow, TOut> map)
    {
        var count = Math.Min(rows.Count, size);
        var items = new List<TOut>(count);
        for (var i = 0; i < count; i++) items.Add(map(rows[i]));
        return new PageDto<TOut>
        {
            Items = items,
            NextCursor = count > 0 && rows.Count > size ? Next(list, key(rows[count - 1]), after) : null,
        };
    }

    // Slice of a sorted list in memory that has a sort key. isAfter = "this row comes strictly after the cursor", so it is
    // false for a head of the list and true for the rest: the start is found by halving. Survives a rebuilt list.
    public static PageDto<T> ByKey<T>(
        IReadOnlyList<T> sorted, int size, Position? after, string list,
        Func<T, (long Major, long Minor, Guid Id)> key, Func<T, Position, bool> isAfter)
    {
        var start = 0;
        if (after is not null)
        {
            var end = sorted.Count;
            while (start < end)
            {
                var mid = start + (end - start) / 2;
                if (isAfter(sorted[mid], after)) end = mid;
                else start = mid + 1;
            }
        }
        var (items, last) = Slice(sorted, start, size);
        return new PageDto<T>
        {
            Items = items,
            NextCursor = last >= 0 && last + 1 < sorted.Count ? Next(list, key(sorted[last]), after) : null,
        };
    }

    // Slice of a list whose order may not leave the server (or is arbitrary). Cursor = (index of the last row, its id).
    // Anchor found at f, saved index s. f <= s: continue after f. f > s (it moved down) or gone: continue AT s, because
    // the row that slid into the anchor's old place has not been shown. So a moved anchor repeats rows (the app drops
    // them) and its own move never skips one.
    public static PageDto<T> ByAnchor<T>(IReadOnlyList<T> ordered, int size, Position? after, string list, Func<T, Guid> id)
    {
        var start = 0;
        if (after is not null)
        {
            var saved = (int)Math.Clamp(after.Major, 0, ordered.Count);
            var found = -1;
            for (var i = 0; i < ordered.Count; i++)
            {
                if (id(ordered[i]) != after.Id) continue;
                found = i;
                break;
            }
            start = found >= 0 && found <= saved ? found + 1 : saved;
        }
        var (items, last) = Slice(ordered, start, size);
        return new PageDto<T>
        {
            Items = items,
            NextCursor = last >= 0 && last + 1 < ordered.Count ? Next(list, (last, 0, id(ordered[last])), after) : null,
        };
    }

    // Rows [start, start + size) and the index of the last one taken (-1 = none).
    private static (List<T> Items, int Last) Slice<T>(IReadOnlyList<T> source, int start, int size)
    {
        var count = Math.Max(0, Math.Min(size, source.Count - start));
        var items = new List<T>(count);
        for (var i = 0; i < count; i++) items.Add(source[start + i]);
        return (items, count == 0 ? -1 : start + count - 1);
    }

    private static string Next(string list, (long Major, long Minor, Guid Id) last, Position? after)
        => KeysetCursor.SignList(list, last.Major, last.Minor, last.Id, (after?.Depth ?? 1) + 1);
}
