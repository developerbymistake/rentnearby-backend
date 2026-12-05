using RentNearBy.Core.DTOs.Outings;

namespace RentNearBy.Core.Interfaces.Outings;

// "N active plans" per city: LivePublic PLANS only (never events, never friends or private outings). The same list for
// every viewer, own plans counted.
public interface IDestinationCounts
{
    // Shared by every viewer (cached): EVERY city with 1 or more plans that is present in the live city catalog plus every
    // popular city of the catalog (0 plans included), ordered activePlans DESC then name (bounded by the catalog; the see-all
    // pages through it). Catalog unavailable = an empty list.
    Task<IReadOnlyList<DestinationDto>> TopAsync(CancellationToken ct = default);
}

public static class DestinationRules
{
    // The cursor scope of GET /trips/destinations (ListPaging.ByAnchor).
    public const string CursorList = "destinations";

    // The anchor id of a city row: the city key as a Guid.
    public static Guid AnchorId(long cityKey) => new(0, 0, 0, BitConverter.GetBytes(cityKey));

    // The Explore home rail of the ordered list: the first max cities, and no popular city is ever left out.
    public static IReadOnlyList<DestinationDto> Home(IReadOnlyList<DestinationDto> top, int max)
        => top.Where((d, i) => i < max || d.Popular).ToList();
}
