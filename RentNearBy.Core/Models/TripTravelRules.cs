using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models.Outings;

// The stored outing facts PUT /trips/{id}/travel starts from.
public sealed record TripTravelFacts(
    string Kind,
    string? DateMode,
    DateOnly? Start,
    DateOnly? End,
    short? WindowMonths,
    DateOnly? WindowUntil,
    DateTime? EventAt,
    DateTime EndsAt,
    short? Adults,
    short? Children);

// What the write sets: dates (plan only), the window, EndsAt and the party.
public sealed record TripTravelWrite(
    string? DateMode,
    DateOnly? Start,
    DateOnly? End,
    short? WindowMonths,
    DateOnly? WindowUntil,
    DateTime EndsAt,
    short Adults,
    short Children)
{
    public bool SameAs(TripTravelFacts f)
        => DateMode == f.DateMode && Start == f.Start && End == f.End && WindowMonths == f.WindowMonths
           && Adults == f.Adults && Children == f.Children;
}

public sealed record TripTravelDecision(TripTravelWrite? Write, string? ErrorType, object? ErrorData = null);

// Pure rules of PUT /trips/{id}/travel (07 3.1 + the LANES BE-6 final fix): the ONLY writer of plan dates after create.
// Plan: rough -> exact, exact -> exact, rough months change (the window counts from today); exact -> rough is refused.
// Event: dates come from the event, the body carries the party only. People: adults 1..12, children 0..11, 12 in all.
public static class TripTravelRules
{
    public const int MaxPeople = OutingLimits.PartyMax;

    public static bool PeopleValid(int adults, int children)
        => adults >= OutingLimits.AdultsMin && children >= 0 && children <= OutingLimits.ChildrenMax && adults + children <= MaxPeople;

    // Unset party = the going count (owner + joined) as adults.
    public static (short Adults, short Children) GoingDefault(int goingCount)
        => ((short)Math.Clamp(goingCount, OutingLimits.AdultsMin, MaxPeople), 0);

    public static TripTravelDecision Check(TravelRequest body, TripTravelFacts f, DateOnly todayIst, DateTime nowUtc)
    {
        if (!PeopleValid(body.Adults, body.Children)) return Fail(SocialErrorTypes.PeopleInvalid);
        var adults = (short)body.Adults;
        var children = (short)body.Children;

        if (f.Kind == OutingKinds.Event)
        {
            if (body.When is not null) return Fail(SocialErrorTypes.InvalidPlan, new { field = "when" });
            return Ok(new TripTravelWrite(null, f.Start, f.End, null, null, f.EndsAt, adults, children));
        }

        var when = body.When;
        if (when is null)
            return Ok(new TripTravelWrite(f.DateMode, f.Start, f.End, f.WindowMonths, f.WindowUntil, f.EndsAt, adults, children));

        switch (OutingDateModes.FromWire(when.Mode))
        {
            case OutingDateModes.Exact:
                if (when.StartDate is not { } start || when.EndDate is not { } end || end < start
                    || start < todayIst || start > todayIst.AddDays(OutingLimits.ExactStartAheadDays))
                    return Fail(SocialErrorTypes.TripDatesInvalid);
                if (OutingClock.Nights(start, end) > OutingLimits.MaxNights) return Fail(SocialErrorTypes.TripTooLong);
                if (when.Months is not null) return Fail(SocialErrorTypes.InvalidPlan, new { field = "months" });
                return Ok(new TripTravelWrite(OutingDateModes.Exact, start, end, null, null, OutingClock.EndsAtExact(end), adults, children));
            case OutingDateModes.Rough:
                if (f.DateMode == OutingDateModes.Exact) return Fail(SocialErrorTypes.TripDatesInvalid);
                if (when.StartDate is not null || when.EndDate is not null) return Fail(SocialErrorTypes.InvalidPlan, new { field = "when" });
                if (when.Months is not { } months || !OutingClock.IsValidWindow(months)) return Fail(SocialErrorTypes.TripDatesInvalid);
                if (f.WindowMonths == months)
                    return Ok(new TripTravelWrite(OutingDateModes.Rough, null, null, f.WindowMonths, f.WindowUntil, f.EndsAt, adults, children));
                var until = OutingClock.WindowUntil(nowUtc, months);
                return Ok(new TripTravelWrite(OutingDateModes.Rough, null, null, (short)months, until, OutingClock.EndsAtRough(until), adults, children));
            default:
                return Fail(SocialErrorTypes.InvalidPlan, new { field = "when" });
        }
    }

    // The frozen facts before and after, for TripPlanLock (07 D7).
    public static RentNearBy.Core.Models.TaxiRequests.PlanLockFacts LockFacts(long cityKey, string? dateMode, DateOnly? start, DateOnly? end,
        short? adults, short? children, DateTime? eventAt, string? place)
        => new(cityKey, start, end, dateMode, adults, children, eventAt, place);

    private static TripTravelDecision Ok(TripTravelWrite w) => new(w, null);

    private static TripTravelDecision Fail(string type, object? data = null) => new(null, type, data);
}
