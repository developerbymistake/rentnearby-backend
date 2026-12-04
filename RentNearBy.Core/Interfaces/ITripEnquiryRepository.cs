using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;

namespace RentNearBy.Core.Interfaces;

public interface ITripEnquiryRepository : IRepository<TripEnquiry>
{
    Task<TripEnquiry?> GetByIdTrackedAsync(Guid id);
    // Tracked.
    Task<IReadOnlyList<TripEnquiry>> GetOpenByTripAsync(Guid tripId, string kind);
    // Tracked; the driver's open local row of this trip and city leg.
    Task<TripEnquiry?> FindOpenStayAsync(Guid tripId, Guid listingId);
    Task<Dictionary<Guid, (DateOnly? Start, DateOnly? End)>> LoadTripDatesAsync(IReadOnlyCollection<Guid> tripIds);
    // AsNoTracking; open rows of this traveller for any of the listings, one query.
    Task<IReadOnlyList<TripEnquiry>> GetOpenByTravellerListingsAsync(Guid travellerId, string kind, IReadOnlyCollection<Guid> listingIds);
    // AsNoTracking; rows this request key already created for the listings (any status).
    Task<IReadOnlyList<TripEnquiry>> GetByClientRequestAsync(Guid travellerId, Guid clientRequestId, IReadOnlyCollection<Guid> listingIds);
    // AsNoTracking; open first, else newest.
    Task<TripEnquiry?> GetLatestByConversationAsync(Guid conversationId);
    Task<Dictionary<Guid, TripEnquiry>> GetLatestByConversationsAsync(IReadOnlyCollection<Guid> conversationIds);
    // Set-based conditional status change (timer); also bumps UpdatedAt. Returns rows affected.
    Task<int> TryTransitionAsync(Guid id, string[] fromStatuses, string toStatus, string? failReason, DateTime nowUtc);
    // AsNoTracking; unconfirmed rows with ExpiresAt <= now or CheckIn < today (IST), as a UNION of two range scans.
    Task<IReadOnlyList<TripEnquiry>> GetExpiredUnconfirmedAsync(DateTime nowUtc, DateOnly todayIst, int take);
    Task<Dictionary<Guid, TripPartyInfo>> LoadPartiesAsync(IReadOnlyCollection<Guid> userIds);
    // Names and the recipient's chat-conversation map for a push about this enquiry.
    Task<TripPushContext> LoadPushContextAsync(TripEnquiry e, Guid recipientUserId, int? total = null);

    // Driver Trip leads (Kind == Taxi, OwnerUserId == driverId); AsNoTracking, newest first.
    Task<(IReadOnlyList<TripEnquiry> Items, bool HasMore)> GetDriverPagedAsync(Guid driverId, string bucket, int page, int pageSize);
    Task<TripDriverCounts> GetDriverCountsAsync(Guid driverId);
    // AsNoTracking; taxi FareSent rows past ExpiresAt.
    Task<IReadOnlyList<TripEnquiry>> GetExpiredFareSentAsync(DateTime nowUtc, int take);
    // Live taxi listings only: (ContactPhone, WhatsAppNumber) per id.
    Task<Dictionary<Guid, (string? Phone, string? WhatsApp)>> LoadTaxiContactsAsync(IReadOnlyCollection<Guid> taxiIds);

    // AsNoTracking, newest first; the enquiries of a page of trips in one query.
    Task<IReadOnlyList<TripEnquiry>> GetByTripsAsync(IReadOnlyCollection<Guid> tripIds);
}
