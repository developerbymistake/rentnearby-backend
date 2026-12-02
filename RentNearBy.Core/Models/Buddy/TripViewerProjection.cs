using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Core.Models.Buddy;

public static class TripPartWords
{
    public const string NotAdded = "NotAdded";
    public const string Arranging = "Arranging";
    public const string Booked = "Booked";
    public const string Completed = "Completed";

    // The words of the owner's card (S15): notAdded | arranging | booked.
    public static string Card(string state) => state switch
    {
        Booked or Completed => "booked",
        Arranging => "arranging",
        _ => "notAdded",
    };
}

public sealed record TripViewerVisible(bool Stay, bool Taxi, IReadOnlyList<TripEnquiry> Enquiries, TripTaxiRequestSummary? TaxiRequest);

// Pure parts of the shared-outing cards that outlive the old viewer page (members read GET /trips/{id} now): which blocks a
// request-joined member may see, the expense cards and the taxi block. Never a phone, plate, price or id of a listing.
public static class TripViewerProjection
{
    private static readonly string[] OpenStay =
    [
        TripEnquiryStatuses.Asked, TripEnquiryStatuses.Offered, TripEnquiryStatuses.Countered,
        TripEnquiryStatuses.FareSent, TripEnquiryStatuses.BookedByTraveller,
    ];

    // Confirmed = the states the viewer card reads as booked (stay: ConfirmedByBoth or BookedByTraveller; taxi: a live booking
    // of the request, or a legacy taxi enquiry booked).
    public static bool StayConfirmed(IReadOnlyList<TripEnquiry> enquiries)
        => enquiries.Any(e => e.Kind == TripEnquiryKinds.Stay && TripEnquiryStatuses.IsBooked(e.Status));

    public static bool TaxiConfirmed(IReadOnlyList<TripEnquiry> enquiries, TripTaxiRequestSummary? request)
        => Taxi(enquiries, request).State is TripPartWords.Booked or TripPartWords.Completed;

    // What a viewer may be shown: everything, or for a request-joined viewer only the confirmed blocks (a hidden block's
    // enquiries and taxi request are dropped, so neither the block, the progress nor a list card can leak it).
    public static TripViewerVisible Visible(bool joinedByRequest, IReadOnlyList<TripEnquiry> enquiries, TripTaxiRequestSummary? request)
    {
        if (!joinedByRequest) return new TripViewerVisible(true, true, enquiries, request);
        var stay = StayConfirmed(enquiries);
        var taxi = TaxiConfirmed(enquiries, request);
        var kept = enquiries.Where(e => (stay || e.Kind != TripEnquiryKinds.Stay) && (taxi || e.Kind != TripEnquiryKinds.Taxi)).ToList();
        return new TripViewerVisible(stay, taxi, kept, taxi ? request : null);
    }

    public static TripExpenseCardDto Card(TripMoneyCard? money, DateOnly? startDate, int dayCount, DateOnly todayIst) => new()
    {
        HasExpenses = money?.HasExpenses ?? false,
        Spent = money?.Spent ?? 0,
        MyShare = money?.MyShare ?? 0,
        DayToday = TripSharingRules.DayToday(startDate, dayCount, todayIst),
        OpenPayments = money?.OpenPayments ?? 0,
        Settled = money?.Settled ?? true,
    };

    public static TripSharedMoneyDto SharedCard(TripMoneyCard? money) => new()
    {
        HasExpenses = money?.HasExpenses ?? false,
        Spent = money?.Spent ?? 0,
        MyShare = money?.MyShare ?? 0,
        OpenPayments = money?.OpenPayments ?? 0,
        Settled = money?.Settled ?? true,
    };

    public static TripViewerTaxiDto Taxi(IReadOnlyList<TripEnquiry> enquiries, TripTaxiRequestSummary? request)
    {
        if (request?.Booking is { } b && b.Status != BookingStates.Cancelled)
            return new TripViewerTaxiDto
            {
                State = b.Status == BookingStates.Completed ? TripPartWords.Completed : TripPartWords.Booked,
                VehicleType = string.IsNullOrWhiteSpace(b.VehicleName) ? null : b.VehicleName,
                DriverFirstName = TripSharingRules.FirstWord(b.DriverName),
                PickupDate = b.DateFrom,
            };
        if (request is { IsActive: true }) return new TripViewerTaxiDto { State = TripPartWords.Arranging };
        var taxis = enquiries.Where(e => e.Kind == TripEnquiryKinds.Taxi).ToList();
        if (taxis.Any(e => e.Status is TripEnquiryStatuses.ConfirmedByBoth or TripEnquiryStatuses.BookedByTraveller))
            return new TripViewerTaxiDto { State = TripPartWords.Booked };
        if (taxis.Any(e => OpenStay.Contains(e.Status))) return new TripViewerTaxiDto { State = TripPartWords.Arranging };
        return new TripViewerTaxiDto();
    }
}
