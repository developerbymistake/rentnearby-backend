using RentNearBy.Core.DTOs.Outings;

namespace RentNearBy.Core.Interfaces.Outings;

// "N active plans" per city: LivePublic PLANS only (never events, never friends or private outings).
public interface IDestinationCounts
{
    // Shared by every viewer (cached): EVERY city with 1 or more plans that is present in the live city catalog, ordered
    // activePlans DESC then name (bounded by the catalog; the see-all pages through it). Catalog unavailable = an empty list.
    Task<IReadOnlyList<DestinationDto>> TopAsync(CancellationToken ct = default);

    // The viewer's OWN LivePublic plans per city key (one statement, never cached): no list shows him his own plans, so
    // they are taken off the shared count.
    Task<IReadOnlyDictionary<long, int>> OwnAsync(Guid me, CancellationToken ct = default);
}

public static class DestinationRules
{
    // The cursor scope of GET /trips/destinations (ListPaging.ByAnchor).
    public const string CursorList = "destinations";

    // The anchor id of a city row: the city key as a Guid.
    public static Guid AnchorId(long cityKey) => new(0, 0, 0, BitConverter.GetBytes(cityKey));

    // What one viewer gets: the shared counts minus his own plans, a city that reaches 0 dropped, the order re-applied,
    // the first limit cities. The shared items are never changed (they are a cached list).
    public static IReadOnlyList<DestinationDto> ForViewer(IReadOnlyList<DestinationDto> top, IReadOnlyDictionary<long, int> own, int limit)
        => top
            .Select(d => own.TryGetValue(d.CityKey, out var mine) && mine > 0
                ? new DestinationDto
                {
                    CityKey = d.CityKey, Name = d.Name, State = d.State, ImageUrl = d.ImageUrl, CoverUrl = d.CoverUrl,
                    ActivePlans = d.ActivePlans - mine,
                }
                : d)
            .Where(d => d.ActivePlans >= 1)
            .OrderByDescending(d => d.ActivePlans)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ThenBy(d => d.CityKey)
            .Take(Math.Max(0, limit))
            .ToList();
}
