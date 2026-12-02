using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Core.Models;

public sealed record TripTaxiBookingSummary(
    Guid BookingId, string Status, DateOnly DateFrom, DateOnly DateTo, string DriverName, string VehicleName, short Seats, string PickupCityName)
{
    public bool IsActive => BookingStates.Active.Contains(Status);
}

// The trip's taxi request (contract section 4): the active one, else the latest; null only when the trip never had one.
public sealed record TripTaxiRequestSummary(Guid RequestId, string State, string View, long Version, TripTaxiBookingSummary? Booking = null)
{
    public bool IsActive => RequestStates.IsActive(State);
    // An active request or booking keeps the trip open (plan lock, completion).
    public bool KeepsTripOpen => IsActive || Booking?.IsActive == true;
}

// Trip detail planLock and taxiRequest (contract section 4), both from the same summary.
public static class TripTaxiRequestFields
{
    // The taxi lock wins; else the booked stay with the earliest check-in that has not ended yet.
    public static TripPlanLockDto PlanLock(TripTaxiRequestSummary? request, IEnumerable<TripEnquiry>? enquiries = null, DateOnly? todayIst = null)
    {
        if (request is { IsActive: true } r && PlanLockReasons.For(r.State) is { } reason)
            return new TripPlanLockDto { Locked = true, Reason = reason, RequestId = r.RequestId };
        var today = todayIst ?? TripExecutionRules.TodayIst(DateTime.UtcNow);
        var stay = (enquiries ?? []).Where(e => StayLockHolds(e, today))
            .OrderBy(e => e.CheckIn).FirstOrDefault();
        return stay != null
            ? new TripPlanLockDto { Locked = true, Reason = PlanLockReasons.StayBookingActive, EnquiryId = stay.Id }
            : new TripPlanLockDto();
    }

    // A booked stay locks the plan only while it can still be cancelled: the cancel rule calls it ended once
    // CheckOut <= today IST, so an ended stay never blocks a delete or an edit that no action could unblock.
    // TripPlanLockReader.BookedStaySql repeats this filter in SQL.
    public static bool StayLockHolds(TripEnquiry e, DateOnly todayIst)
        => e.Kind == TripEnquiryKinds.Stay && TripEnquiryStatuses.IsBooked(e.Status) && (e.CheckOut is not { } checkOut || checkOut > todayIst);

    public static TripTaxiRequestRefDto? Ref(TripTaxiRequestSummary? request)
        => request is { } r ? new TripTaxiRequestRefDto { RequestId = r.RequestId, State = r.State, View = r.View, Version = r.Version } : null;
}
