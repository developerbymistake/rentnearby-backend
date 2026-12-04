using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models;

namespace RentNearBy.Core.Interfaces;

public interface ITaxiWaysSearch
{
    // null = the network is not available (handler answers 503).
    Task<TaxiWaysResultDto?> SearchAsync(TaxiWaysQuery q, CancellationToken ct = default);
    // Same plan cache as SearchAsync, no destination block and no DB; null = the network is not available.
    Task<TaxiWaysAvailabilityDto?> AvailableAsync(TaxiWaysQuery q, CancellationToken ct = default);
    // Every driver whose own route covers the whole way, in SearchAsync's order and not cut to its top list (the pages of the
    // route feed's passing tier). null = the network is not available.
    async Task<IReadOnlyList<WayDriverDto>?> AllTheWayAsync(TaxiWaysQuery q, CancellationToken ct = default)
        => (await SearchAsync(q, ct))?.AllTheWay;
    // null = the key does not match the current network; throws TaxiWaysUnavailableException when there is no network.
    Task<WayPlanDetailDto?> PlanAsync(string planKey, int people, CancellationToken ct = default);
    Task<WayDriverPageDto?> LegDriversAsync(string legKey, LegDriverQuery q, CancellationToken ct = default);
    // Server fares of these taxis on the stretch of legKey, from the same links the search priced (one per taxi). A taxi not on
    // the stretch, an unknown key or no network is simply absent. excludeRoute: the previous car's route (BuildPlan's rule).
    Task<Dictionary<Guid, LegTaxiFare>> LegFaresAsync(
        string legKey, IReadOnlyCollection<Guid> taxiIds, Guid? excludeRoute = null, CancellationToken ct = default);
}
