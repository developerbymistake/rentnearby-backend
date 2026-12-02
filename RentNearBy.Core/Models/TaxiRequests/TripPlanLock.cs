using RentNearBy.Core.DTOs.TaxiRequests;

namespace RentNearBy.Core.Models.TaxiRequests;

// A refusal the API writes as is (status, error.type, message, data).
public sealed record TripLockRefusal(int StatusCode, string ErrorType, string Message, PlanLockedData? Data);

// What a taxi driver or a stay host was told about the outing: the facts the lock freezes. DateMode = the stored code
// (X / R, null for an event); EventPlace = the stored venue name.
public sealed record PlanLockFacts(
    long CityKey,
    DateOnly? Start,
    DateOnly? End,
    string? DateMode,
    short? Adults,
    short? Children,
    DateTime? EventAt,
    string? EventPlace);

// Decisions 14, 20, 23c and 07 D7: while a taxi request or booking, or a booked stay, of the outing is active, its city,
// dates, date mode, people and (event) time and place are frozen. Places, manual days, title, about and seats stay free.
public static class TripPlanLock
{
    public static bool IsStructuralChange(PlanLockFacts stored, PlanLockFacts incoming)
        => stored.CityKey != incoming.CityKey
           || stored.Start != incoming.Start
           || stored.End != incoming.End
           || stored.DateMode != incoming.DateMode
           || stored.Adults != incoming.Adults
           || stored.Children != incoming.Children
           || stored.EventAt?.ToUniversalTime() != incoming.EventAt?.ToUniversalTime()
           || !string.Equals(stored.EventPlace ?? string.Empty, incoming.EventPlace ?? string.Empty, StringComparison.Ordinal);

    public static string MessageFor(string reason) => PlanLockReasons.MessageFor(reason);

    public static string DeleteMessage => PlanLockReasons.DeleteMessage;

    // null = the write may go on (not locked, or nothing frozen changed).
    public static TripLockRefusal? UpdateRefusal(string? lockReason, Guid? requestId, PlanLockFacts stored, PlanLockFacts incoming, Guid? enquiryId = null)
        => lockReason is { } reason && IsStructuralChange(stored, incoming)
            ? new TripLockRefusal(409, TaxiRequestErrorTypes.PlanLocked, MessageFor(reason), Data(reason, requestId, enquiryId))
            : null;

    public static TripLockRefusal? DeleteRefusal(string? lockReason, Guid? requestId, Guid? enquiryId = null)
        => lockReason is { } reason
            ? new TripLockRefusal(409, TaxiRequestErrorTypes.PlanLocked, PlanLockReasons.DeleteMessageFor(reason), Data(reason, requestId, enquiryId))
            : null;

    // P25, contract section 1 exception 2: old local taxi writers stop while a taxi request of the trip is active.
    public static TripLockRefusal? LegacyTaxiBlock(bool hasActiveRequest)
        => hasActiveRequest
            ? new TripLockRefusal(409, TaxiRequestErrorTypes.TaxiRequestActive,
                TaxiRequestErrorTypes.Messages[TaxiRequestErrorTypes.TaxiRequestActive], null)
            : null;

    private static PlanLockedData Data(string reason, Guid? requestId, Guid? enquiryId)
        => new() { Reason = reason, RequestId = requestId, EnquiryId = enquiryId };
}
