using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Core.Models.Outings;

public static class ArrangeStates
{
    public const string None = "none", Asked = "asked", Offered = "offered", Booked = "booked";
}

public static class ArrangeSources
{
    public const string Request = "request", Enquiry = "enquiry";
}

// The owner's stay or taxi of one plan or event.
public sealed record ArrangePart(string State, string? Source = null, Guid? EnquiryId = null, Guid? RequestId = null, string? Name = null)
{
    public static readonly ArrangePart Nothing = new(ArrangeStates.None);

    // Everything but a booking is still missing.
    public bool Missing => State != ArrangeStates.Booked;
}

// THE one rule of "has the owner arranged his stay and taxi" (trip reminders contract section 2). The 15, 7 and 3 day pushes,
// the Home card and the trip page flag all ask here. Owner data only: his own enquiries and the trip's taxi request.
public static class TripArrangeRules
{
    public const int ShowDays = 15;

    public static readonly string[] BookedStatuses = [TripEnquiryStatuses.ConfirmedByBoth, TripEnquiryStatuses.BookedByTraveller];
    public static readonly string[] OfferedStatuses = [TripEnquiryStatuses.Offered, TripEnquiryStatuses.FareSent];
    public static readonly string[] AskedStatuses = [TripEnquiryStatuses.Asked, TripEnquiryStatuses.Countered];

    public static ArrangePart Stay(IEnumerable<TripEnquiry> ownerEnquiries)
        => FromEnquiries(ownerEnquiries.Where(e => e.Kind == TripEnquiryKinds.Stay).ToList());

    // The taxi request of the new flow wins; old enquiry rows count only when it holds nothing.
    public static ArrangePart Taxi(IEnumerable<TripEnquiry> ownerEnquiries, TripTaxiRequestSummary? request)
    {
        if (request?.Booking is { } booking && booking.Status != BookingStates.Cancelled)
            return new(ArrangeStates.Booked, ArrangeSources.Request, RequestId: request.RequestId, Name: Clean(booking.DriverName));
        if (request is { IsActive: true })
            return new(ArrangeStates.Asked, ArrangeSources.Request, RequestId: request.RequestId);
        return FromEnquiries(ownerEnquiries.Where(e => e.Kind == TripEnquiryKinds.Taxi).ToList());
    }

    // More than a full party cannot ring one taxi; a request that is already running stays reachable.
    public static bool CanRequestTaxi(int goingCount, bool requestActive) => goingCount <= OutingLimits.PartyMax || requestActive;

    // The stay and taxi card of the trip page. The owner also keeps it while he holds anything, whatever the dates became.
    public static bool Shown(
        string kind, string? dateMode, DateOnly? start, DateOnly? end, bool completed, DateOnly todayIst, bool isOwner, bool ownerHasAny,
        DateOnly? windowUntil = null)
    {
        if (completed || (end is { } last && todayIst > last)) return false;
        if (kind == OutingKinds.Plan && dateMode == OutingDateModes.Rough)
            return windowUntil is not { } until || todayIst >= until.AddDays(-ShowDays) || (isOwner && ownerHasAny);
        if (start is not { } first || todayIst >= first.AddDays(-ShowDays)) return true;
        return isOwner && ownerHasAny;
    }

    private static ArrangePart FromEnquiries(IReadOnlyList<TripEnquiry> rows)
        => Pick(rows, BookedStatuses, ArrangeStates.Booked)
           ?? Pick(rows, OfferedStatuses, ArrangeStates.Offered)
           ?? Pick(rows, AskedStatuses, ArrangeStates.Asked)
           ?? ArrangePart.Nothing;

    private static ArrangePart? Pick(IReadOnlyList<TripEnquiry> rows, string[] statuses, string state)
    {
        var row = rows.Where(e => Array.IndexOf(statuses, e.Status) >= 0)
            .OrderByDescending(e => e.UpdatedAt).ThenBy(e => e.Id).FirstOrDefault();
        return row is null ? null : new(state, ArrangeSources.Enquiry, EnquiryId: row.Id, Name: Clean(row.ListingName));
    }

    private static string? Clean(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();
}
