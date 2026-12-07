using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models.TaxiRequests;

public sealed record TaxiRequestError(int Status, string Type, string Message, object? Data = null);

// What the server knows when it checks a create (07 section 3.3). Kind = the stored outing code (P / E / R). Start / End =
// the exact plan dates (arrival and leaving day). Pickup and drop keys are the live T1 lists of the outing city;
// CityDrivers counts the pool of drivers with a route into the city.
public sealed record TaxiCreateFacts(
    string Kind,
    DateOnly? Start,
    DateOnly? End,
    bool Rough,
    int? WindowMonths,
    bool TripCompleted,
    DateOnly TodayIst,
    DateTime NowUtc,
    long CityKey,
    IReadOnlyCollection<long> PickupKeys,
    IReadOnlyCollection<long> DropKeys,
    int CityDrivers,
    int Travellers,
    DateTime? EventAt);

// A create that passed every rule: what the request row stores besides the snapshot.
public sealed record TaxiCreatePlan(
    TaxiDateRange Occupied,
    long DispatchCityKey,
    long MatchToCityKey,
    long? MatchFromCityKey,
    long? PickupCityKey,
    long? DropCityKey,
    bool DropSameAsPickup,
    IReadOnlyList<DateOnly> SightseeingDates,
    int Seats,
    DateTime? EventAt);

public sealed record TaxiCreateCheck(TaxiCreatePlan? Plan, TaxiRequestError? Error);

// Drivers for the planned request: Listed = registered with the route and fitting it; RingReady = of those, the ones a
// ring can reach; Ringable = ring-ready with the dates free (busy with another ring still counts).
public sealed record TaxiCreateReadiness(int Listed, int RingReady, int Ringable);

// Another trip of the same traveller that already holds a taxi request or booking on overlapping dates (O3 + O10).
public sealed record TaxiOverlap(Guid TripId, string TripName, Guid RequestId, DateOnly DateFrom, DateOnly DateTo);

public sealed record TaxiCancelPlan(string EndReason, string? Chip, string CancelledBy);

public sealed record TaxiCancelCheck(TaxiCancelPlan? Plan, TaxiRequestError? Error, bool AlreadyDone);

// Pure rules of contract T2 (create) and T5 (cancel). The service runs them twice: before the trip lock (fast refusal)
// and again under the lock with the fresh trip row.
public static class TaxiRequestCreateRules
{
    public const string BadRequestType = "BadRequest";
    public const string SeatsMessage = "Choose 4, 6, 7 or 12 seats";
    public const string ReasonMessage = "Choose why you cancel";
    public const string ChipMessage = "Choose a valid reason";
    public const string TripCompletedMessage = "This trip is complete. Plan changes are off.";

    // At most one taxi day per trip day: a plan is 5 nights at most, so 6 dates.
    public const int MaxSightseeingDates = 6;
    // A ring (5 min) and a confirm (15 min) need time; a taxi asked for less than this before the event is refused.
    public const int EventMinLeadMinutes = 60;

    // A bike ride never has a taxi (pickup places, create, service): one refusal, before anything else.
    public static TaxiRequestError? RideRefusal(string kind)
        => kind == OutingKinds.Ride ? Error(409, SocialErrorTypes.TaxiNotForRides) : null;

    public static TaxiCreateCheck Check(CreateTaxiRequestDto body, TaxiCreateFacts facts)
    {
        if (RideRefusal(facts.Kind) is { } ride) return new TaxiCreateCheck(null, ride);
        var isEvent = facts.Kind == OutingKinds.Event;
        var pickupOn = body.Pickup?.On == true;
        var sightseeingOn = body.Sightseeing?.On == true;
        var dropOn = body.Drop?.On == true;

        if (isEvent && (sightseeingOn || dropOn)) return Fail(400, SocialErrorTypes.EventTaxiShape);
        if (!isEvent && !pickupOn && !sightseeingOn && !dropOn) return Fail(400, TaxiRequestErrorTypes.TaxiSectionsRequired);
        if (!TaxiRequestSeats.IsValid(body.Seats)) return Fail(400, BadRequestType, SeatsMessage);
        if (facts.Travellers > TaxiRequestSeats.MaxTravellers) return Fail(400, TaxiRequestErrorTypes.TooManyTravellers);
        if (!TaxiRequestSeats.Holds(body.Seats, facts.Travellers)) return Fail(400, TaxiRequestErrorTypes.SeatsTooFew);
        if (facts.TripCompleted) return Fail(409, TripEnquiryErrorTypes.TripCompleted, TripCompletedMessage);

        if (isEvent) return CheckEvent(body, facts, pickupOn);

        if (facts.Rough || facts.Start is not { } start || facts.End is not { } end || end < start)
            return new TaxiCreateCheck(null, DatesRequired(facts.WindowMonths));

        List<DateOnly> dates = [];
        if (sightseeingOn)
        {
            dates = [.. body.Sightseeing!.Dates ?? []];
            if (dates.Count == 0 || dates.Count > MaxSightseeingDates || dates.Distinct().Count() != dates.Count
                || dates.Any(d => d < start || d > end))
                return Fail(400, SocialErrorTypes.SightseeingDatesInvalid);
            dates.Sort();
        }

        var sameAsPickup = dropOn && body.Drop!.SameAsPickup;
        if (sameAsPickup && !pickupOn) return Fail(409, TaxiRequestErrorTypes.DropNotAvailable);

        if ((pickupOn && start < facts.TodayIst) || (dropOn && end < facts.TodayIst) || dates.Any(d => d < facts.TodayIst))
            return Fail(409, TaxiRequestErrorTypes.DayInPast);

        long? pickupKey = null;
        if (pickupOn)
        {
            if (body.Pickup!.CityKey is not { } key || !facts.PickupKeys.Contains(key)) return Fail(409, TaxiRequestErrorTypes.PickupNotAvailable);
            pickupKey = key;
        }

        long? dropKey = null;
        if (dropOn)
        {
            if (sameAsPickup) dropKey = pickupKey;
            else if (body.Drop!.CityKey is { } key && facts.DropKeys.Contains(key)) dropKey = key;
            else return Fail(409, TaxiRequestErrorTypes.DropNotAvailable);
        }

        if (!pickupOn && !dropOn && facts.CityDrivers < 1) return Fail(409, TaxiRequestErrorTypes.NoDriversNearHere);

        var occupied = TaxiDateRange.Occupied(pickupOn, dropOn, start, end, dates)
            ?? throw new InvalidOperationException("A checked create always occupies a range");
        var (dispatch, matchTo, matchFrom) = DispatchKeys(pickupKey, dropKey, facts.CityKey);
        return new TaxiCreateCheck(new TaxiCreatePlan(occupied, dispatch, matchTo, matchFrom, pickupKey, dropKey, sameAsPickup, dates, body.Seats, null), null);
    }

    // Event: only pickup and car. Pickup on = a hub of the pickup list to the event; pickup off = an in-city ride from the
    // event city pool. Drop = the event place (set by the server), date and time from the event.
    private static TaxiCreateCheck CheckEvent(CreateTaxiRequestDto body, TaxiCreateFacts facts, bool pickupOn)
    {
        if (facts.EventAt is not { } eventAt) return Fail(400, SocialErrorTypes.EventTaxiShape);
        var at = DateTime.SpecifyKind(eventAt.ToUniversalTime(), DateTimeKind.Utc);
        if (at <= facts.NowUtc) return Fail(409, TaxiRequestErrorTypes.DayInPast);
        if (at - facts.NowUtc < TimeSpan.FromMinutes(EventMinLeadMinutes)) return Fail(409, SocialErrorTypes.EventTooSoon);

        long? pickupKey = null;
        if (pickupOn)
        {
            if (body.Pickup!.CityKey is not { } key || !facts.PickupKeys.Contains(key)) return Fail(409, TaxiRequestErrorTypes.PickupNotAvailable);
            pickupKey = key;
        }
        else if (facts.CityDrivers < 1) return Fail(409, TaxiRequestErrorTypes.NoDriversNearHere);

        var occupied = TaxiDateRange.Single(OutingClock.EventDate(at));
        var (dispatch, matchTo, matchFrom) = DispatchKeys(pickupKey, null, facts.CityKey);
        return new TaxiCreateCheck(new TaxiCreatePlan(occupied, dispatch, matchTo, matchFrom, pickupKey, null, false, [], body.Seats, at), null);
    }

    // 409 TripDatesRequired {dateMode:"rough", windowMonths}: the app opens the travel details screen once and retries.
    public static TaxiRequestError DatesRequired(int? windowMonths)
        => Error(409, TaxiRequestErrorTypes.TripDatesRequired,
            data: new TripDatesRequiredData { DateMode = OutingDateModes.WireRough, WindowMonths = windowMonths });

    // A request nobody can be rung for would only expire later; it is refused at once instead. Busy = drivers a ring can
    // reach exist but all are booked on these dates; otherwise nobody is ready.
    public static TaxiRequestError? ReadinessError(TaxiCreateReadiness readiness)
        => readiness.Ringable > 0 ? null
            : Error(409, readiness.RingReady > 0 ? TaxiRequestErrorTypes.AllDriversBusy : TaxiRequestErrorTypes.NoReadyDriver);

    // One city per outing. Pickup = routes from the pickup hub into the city; drop without pickup = routes from the drop
    // hub into the city; sightseeing only (or an event without pickup) = any route into the city. The pool key follows.
    public static (long Dispatch, long MatchTo, long? MatchFrom) DispatchKeys(long? pickupKey, long? dropKey, long cityKey)
    {
        if (pickupKey is { } p) return (p, cityKey, p);
        if (dropKey is { } d) return (d, cityKey, d);
        return (cityKey, cityKey, null);
    }

    // Party of one taxi / stay ask: the stored adults + children, else the going count (owner + joined) as adults.
    public static int TravellersOf(short? adults, short? children, int goingCount)
        => adults is { } a ? Math.Clamp(a + (children ?? 0), 1, short.MaxValue) : PartyDefault(goingCount);

    public static int PartyDefault(int goingCount) => Math.Clamp(goingCount, 1, TaxiRequestSeats.MaxTravellers);

    // P25: an open local taxi ask or booking from the old routes blocks a new request. Journey cars never block.
    public static LegacyTaxiActiveData? LegacyBlock(IEnumerable<TripEnquiry> rows)
    {
        var open = rows
            .Where(e => e.Kind == TripEnquiryKinds.Taxi && e.TripId != null && TripEnquiryStatuses.Open.Contains(e.Status) && !TripSegmentRows.IsSegment(e))
            .Select(e => new LegacyTaxiEnquiryDto { Id = e.Id, Booked = TripEnquiryStatuses.Booked.Contains(e.Status) })
            .ToList();
        return open.Count == 0 ? null : new LegacyTaxiActiveData { Enquiries = open };
    }

    public static TaxiRequestError OverlapError(TaxiOverlap overlap)
    {
        var name = string.IsNullOrWhiteSpace(overlap.TripName) ? "another trip" : overlap.TripName.Trim();
        return new(409, TaxiRequestErrorTypes.OverlappingTaxiRequest, TaxiRequestErrorTypes.OverlappingTaxiRequestMessage(name),
            new OverlappingTaxiRequestData
            {
                TripId = overlap.TripId,
                TripName = name,
                RequestId = overlap.RequestId,
                DateFrom = overlap.DateFrom,
                DateTo = overlap.DateTo,
            });
    }

    public static TaxiRequestError LegacyError(LegacyTaxiActiveData data)
        => new(409, TaxiRequestErrorTypes.LegacyTaxiActive, TaxiRequestErrorTypes.Messages[TaxiRequestErrorTypes.LegacyTaxiActive], data);

    // T5. AlreadyDone = the request is already cancelled: the repeat answers 200 with the current object.
    public static TaxiCancelCheck CancelCheck(string state, string? reason, string? chip)
    {
        if (reason is null || !RequestEndReasons.TravellerChoices.Contains(reason)) return CancelFail(400, BadRequestType, ReasonMessage);
        if (chip is not null && !ReasonChips.IsValid(chip)) return CancelFail(400, BadRequestType, ChipMessage);
        switch (state)
        {
            case RequestStates.Cancelled:
                return new TaxiCancelCheck(null, null, true);
            case RequestStates.Open or RequestStates.Collecting or RequestStates.Selected:
                return new TaxiCancelCheck(new TaxiCancelPlan(reason, null, BookingCancelledBy.Traveller), null, false);
            case RequestStates.Booked:
                return chip is null
                    ? CancelFail(400, TaxiRequestErrorTypes.ReasonRequired)
                    : new TaxiCancelCheck(new TaxiCancelPlan(RequestEndReasons.BookingCancelledByTraveller, chip, BookingCancelledBy.Traveller), null, false);
            default:
                return CancelFail(409, TaxiRequestErrorTypes.TaxiRequestStateInvalid);
        }
    }

    public const int AdminNoteMaxLength = 300;

    // AD4: the trimmed note is 1 to 300 characters. Note = the text to store; Error = 400 BadRequest.
    public static (string? Note, TaxiRequestError? Error) AdminNoteCheck(string? note)
    {
        var text = note?.Trim() ?? "";
        return text.Length is < 1 or > AdminNoteMaxLength
            ? (null, Error(400, BadRequestType, $"Note must be 1 to {AdminNoteMaxLength} characters"))
            : (text, null);
    }

    public static TaxiRequestError Error(int status, string type, string? message = null, object? data = null)
        => new(status, type, message ?? TaxiRequestErrorTypes.Messages.GetValueOrDefault(type)
            ?? (SocialErrorTypes.Contract.ContainsKey(type) ? SocialErrorTypes.MessageOf(type) : type), data);

    private static TaxiCreateCheck Fail(int status, string type, string? message = null) => new(null, Error(status, type, message));

    private static TaxiCancelCheck CancelFail(int status, string type, string? message = null) => new(null, Error(status, type, message), false);
}
