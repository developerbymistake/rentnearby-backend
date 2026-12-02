using RentNearBy.Core.DTOs.Responses;

namespace RentNearBy.Core.Models;

// Postgres orders uuid by its bytes, which is the ordinal order of the lower-case text form (not Guid.CompareTo).
public static class PgUuid
{
    public static int Compare(Guid a, Guid b) => string.CompareOrdinal(a.ToString("D"), b.ToString("D"));
}

// Keyset of the city stay list: PriorityRank DESC, Id ASC.
public sealed record StayNearCursor(short Rank, Guid Id)
{
    // The last row of a page in SQL order (the repository returns the page re-sorted by distance).
    public static StayNearCursor? Last(IReadOnlyList<StayNearbyDto> page)
    {
        if (page.Count == 0) return null;
        var rank = page.Min(s => s.PriorityRank);
        var id = page.Where(s => s.PriorityRank == rank).Select(s => s.Id).Aggregate((a, b) => PgUuid.Compare(a, b) >= 0 ? a : b);
        return new StayNearCursor(rank, id);
    }
}

// Keyset of the city taxi list: PriorityRank DESC, Fare ASC (LocalDayRate or MinFare, missing = int.MaxValue), Id ASC.
public sealed record TaxiNearCursor(short Rank, int Fare, Guid Id)
{
    public static int FareOf(TaxiBrowseDto t, bool localRateOnly) => (localRateOnly ? t.LocalDayRate : t.MinFare) ?? int.MaxValue;

    public static TaxiNearCursor? Last<T>(IReadOnlyList<T> page, Func<T, TaxiBrowseDto> item, bool localRateOnly)
        => page.Count == 0 ? null : Of(item(page[^1]), localRateOnly);

    public static TaxiNearCursor Of(TaxiBrowseDto t, bool localRateOnly) => new(t.PriorityRank, FareOf(t, localRateOnly), t.Id);
}
