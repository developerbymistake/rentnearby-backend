using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models;

// The plan facts a stay ask by dates is checked against (07 D2): Start = arrival day, End = leaving day (exact plan),
// Kind = the stored outing code (P / E / R).
public sealed record TripStayFacts(string Kind, string? DateMode, DateOnly? Start, DateOnly? End, int? WindowMonths)
{
    // A ride has one date: it reads as an exact stay of RideStayNights from the ride day.
    public static TripStayFacts Of(string kind, string? dateMode, DateOnly? start, DateOnly? end, int? windowMonths)
        => kind == OutingKinds.Ride
            ? new(kind, OutingDateModes.Exact, start, start?.AddDays(OutingLimits.RideStayNights), null)
            : new(kind, dateMode, start, end, windowMonths);
}

// Error type + HTTP status of a refused stay date range (the data of TripDatesRequired is filled by the caller).
public sealed record TripStayDateError(int Status, string Type);

// Pure rules of a stay ask keyed by (plan, checkIn, checkOut) (07 section 3.6). Order: rough dates -> event -> outside the
// trip -> past. One open stay row per plan and stay (ux_tripenquiries_open_stay); the night-by-night view sends one row per
// night and adjacent rows merge as before.
public static class TripStayDates
{
    // The one shortlist step of a one-city plan.
    public const string StepKey = "stay";

    public static bool IsStepKey(string? key) => key == StepKey;

    // The leaving day a stay may run to: the stored end, or for a ride the day after the ride.
    public static DateOnly? StayEnd(string kind, DateOnly? start, DateOnly? end)
        => kind == OutingKinds.Ride ? start?.AddDays(OutingLimits.RideStayNights) : end;

    public static TripStayDateError? Check(TripStayFacts f, DateOnly checkIn, DateOnly checkOut, DateOnly todayIst)
    {
        if (f.Kind == OutingKinds.Event) return new(409, SocialErrorTypes.StayNotForEvents);
        if (f.DateMode != OutingDateModes.Exact || f.Start is not { } start || f.End is not { } end)
            return new(409, SocialErrorTypes.TripDatesRequired);
        if (!Inside(start, end, checkIn, checkOut) || Nights(checkIn, checkOut) > OutingLimits.MaxNights)
            return new(400, SocialErrorTypes.StayDatesOutsideTrip);
        if (checkIn < todayIst) return new(409, SocialErrorTypes.DayInPast);
        return null;
    }

    // [checkIn, checkOut) inside [start, end]: check-out at the latest on the leaving day.
    public static bool Inside(DateOnly start, DateOnly end, DateOnly checkIn, DateOnly checkOut)
        => checkIn >= start && checkIn < checkOut && checkOut <= end;

    public static int Nights(DateOnly checkIn, DateOnly checkOut) => checkOut.DayNumber - checkIn.DayNumber;

    // The stay window of the plan from today on (past nights trimmed); null = no night left.
    public static (DateOnly CheckIn, DateOnly CheckOut)? Window(DateOnly start, DateOnly end, DateOnly todayIst)
    {
        var from = start < todayIst ? todayIst : start;
        return from < end ? (from, end) : null;
    }
}
