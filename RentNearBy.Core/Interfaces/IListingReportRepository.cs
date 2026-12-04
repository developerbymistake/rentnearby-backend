using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Interfaces;

public interface IListingReportRepository
{
    Task AddAsync(ListingReport report);
    Task<bool> HasPendingReportForListingAsync(Guid listingId, string listingType);
    Task<bool> HasPendingReportFromReporterAsync(Guid listingId, string listingType, Guid reporterUserId);
    Task<ListingReport?> GetByIdAsync(Guid id);
    Task<PagedResult<ListingReport>> GetPagedAsync(int page, int pageSize, string? status);
    Task<(List<ListingReport> Items, bool HasMore)> GetAfterCursorAsync(int pageSize, string? status, DateTime? afterAt, Guid? afterId);
    Task<int> AutoResolvePendingForListingAsync(Guid listingId, string listingType);
    Task<int> AutoResolvePendingForListingsAsync(IEnumerable<Guid> listingIds, string listingType);
    Task ResolveAsync(Guid reportId, Guid? adminId, string resolutionAction);
    Task<PagedResult<ListingReport>> GetPagedForListingAsync(Guid listingId, string listingType, int page, int pageSize);
    Task<PagedResult<ListingReport>> GetPagedForReporterAsync(Guid reporterUserId, int page, int pageSize);
    // Keyset pages (CreatedAt DESC, Id DESC): the rows strictly after (afterAt, afterId); both null = from the newest.
    Task<List<ListingReport>> GetForListingAfterAsync(Guid listingId, string listingType, DateTime? afterAt, Guid? afterId, int take);
    Task<List<ListingReport>> GetForReporterAfterAsync(Guid reporterUserId, DateTime? afterAt, Guid? afterId, int take);
    Task<Dictionary<Guid, int>> GetPendingCountsForListingsAsync(IEnumerable<Guid> listingIds, string listingType);
}
