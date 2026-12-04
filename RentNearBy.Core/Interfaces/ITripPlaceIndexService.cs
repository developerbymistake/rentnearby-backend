using RentNearBy.Core.Models;

namespace RentNearBy.Core.Interfaces;

// The gzipped place name index {version, spots: [[name, cityKey, category]]}, built from the cached state map packs, no
// database and no Atlas change (Buddy_resume/search_gap/PLAN.md 2.4). The app searches it on the phone.
public sealed record TripPlaceIndex(string Version, byte[] Gzip);

public interface ITripPlaceIndexService
{
    // version = the pack tag of packs (the ETag of the route). Built once per version and kept in memory (single flight).
    // A pack that cannot be loaded = the previous build (it keeps its own Version), or null when there is none: a partial
    // index is never answered and never kept. A known empty pack list is an empty index.
    Task<TripPlaceIndex?> GetAsync(string version, IReadOnlyList<TripMapPackInfo> packs, CancellationToken ct = default);
}
