using System.Text.Json;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Core.Models;

public static class TripProblemKinds
{
    public const string DriverNoShow = "DriverNoShow", HostNoRoom = "HostNoRoom", RoadClosed = "RoadClosed", Other = "Other";
    public static readonly string[] All = [DriverNoShow, HostNoRoom, RoadClosed, Other];

    public static string? FailReasonOf(string kind) => kind switch
    {
        DriverNoShow => TripFailReasons.ProblemDriverNoShow,
        HostNoRoom => TripFailReasons.ProblemHostNoRoom,
        _ => null,
    };

    public static bool MarksBooking(string kind) => kind is DriverNoShow or HostNoRoom;

    public static string ExpectedKind(string problemKind) => problemKind == DriverNoShow ? TripEnquiryKinds.Taxi : TripEnquiryKinds.Stay;
}

public static class TripBookingStates
{
    public const string Draft = "draft", PlanOnly = "planOnly", Confirming = "confirming", Ready = "ready", Completed = "completed";


    public static bool IsOpenForCompletion(TripEnquiry e) =>
        e.Status is TripEnquiryStatuses.Asked or TripEnquiryStatuses.Offered or TripEnquiryStatuses.Countered or TripEnquiryStatuses.FareSent;

    // Blocker 16.3 item 7: an active taxi request or booking keeps the trip open too.
    public static bool IsOpenForCompletion(TripTaxiRequestSummary? taxiRequest) => taxiRequest?.KeepsTripOpen == true;

    public static bool AnyOpenForCompletion(IEnumerable<TripEnquiry> enquiries, TripTaxiRequestSummary? taxiRequest)
        => IsOpenForCompletion(taxiRequest) || enquiries.Any(IsOpenForCompletion);

    // Confirmed by the host or driver too; booked by the traveller alone is still waiting.
    public static bool IsSettled(TripEnquiry e) => e.Status == TripEnquiryStatuses.ConfirmedByBoth;
}

public enum TripCompleteVerdict { Ok, NotPlanned, NotEnded, DatesRequired }

// Complete: Planned only; from the last day, or earlier only when every step is settled and at least one is done.
public static class TripCompleteRules
{
    public const string ClosedReason = "TripCompleted";

    public const string TaxiRequestOpenMessage = "Cancel the taxi request first.";
    public const string TaxiBookingOpenMessage = "Your taxi booking is still active. End or cancel it first.";

    // Complete is refused (409 PlanLocked) while the trip's taxi request or booking is active: only the taxi request
    // service can end it and tell the drivers. null = no refusal.
    public static TripLockRefusal? TaxiRefusal(TripTaxiRequestSummary? taxiRequest)
    {
        if (taxiRequest is not { KeepsTripOpen: true } r) return null;
        var reason = PlanLockReasons.For(r.State)
            ?? (r.Booking?.IsActive == true ? PlanLockReasons.TaxiBookingActive : PlanLockReasons.TaxiRequestActive);
        var message = reason == PlanLockReasons.TaxiBookingActive ? TaxiBookingOpenMessage : TaxiRequestOpenMessage;
        return new TripLockRefusal(409, TaxiRequestErrorTypes.PlanLocked, message,
            new RentNearBy.Core.DTOs.TaxiRequests.PlanLockedData { Reason = reason, RequestId = r.RequestId });
    }

}

// A plan edit that cuts a day or moves the start across a confirmed or booked night or taxi day is refused.
public static class TripBookedRange
{
    public const string Code = "BOOKED_IN_RANGE";

    public static bool Strands(DateOnly? oldStart, int oldDays, DateOnly? newStart, int newDays, IEnumerable<TripEnquiry> enquiries)
    {
        if (oldStart is not { } from || newStart is not { } to) return false;
        var last = to.AddDays(newDays - 1);
        foreach (var e in enquiries.Where(e => TripEnquiryStatuses.IsBooked(e.Status) && !TripSegmentRows.IsSegment(e)))
            foreach (var d in TripBookingMap.DaysOf(e, from, oldDays))
            {
                var date = from.AddDays(d - 1);
                if (date < to || date > last) return true;
            }
        return false;
    }
}

// Night (stay) and day (taxi) numbers 1-based, as in the plan.
public static class TripBookingMap
{
    // Every day of a trip has a night, so both kinds run to dayCount. A taxi row covers dates, not plan day numbers:
    // CheckIn + (d - first day), so a start-date change never re-maps a booking.
    public static List<int> DaysOf(TripEnquiry e, DateOnly? start, int dayCount)
    {
        var taxi = e.Kind == TripEnquiryKinds.Taxi;
        var days = new List<int>();

        if (taxi && !string.IsNullOrWhiteSpace(e.DaysJson))
        {
            try { days.AddRange(JsonSerializer.Deserialize<int[]>(e.DaysJson) ?? []); }
            catch (JsonException) { }
        }
        if (taxi && days.Count > 0 && start is { } from && e.CheckIn is { } checkIn)
        {
            var first = days.Min();
            days = days.Select(d => checkIn.AddDays(d - first).DayNumber - from.DayNumber + 1).ToList();
        }
        else if (days.Count == 0 && start is { } s && e.CheckIn is { } a)
        {
            var last = e.CheckOut?.AddDays(-1) ?? a;
            for (var d = a; d <= last; d = d.AddDays(1)) days.Add(d.DayNumber - s.DayNumber + 1);
        }
        if (days.Count == 0 && e.Day is { } one) days.Add(one);
        return days.Where(d => d >= 1 && d <= dayCount).Distinct().ToList();
    }
}

public static class TripTravelStates
{
    public const string NotPlanned = "notPlanned", Own = "own", Saved = "saved", Asked = "asked", Free = "free",
        PartlyBooked = "partlyBooked", Booked = "booked", Confirmed = "confirmed", DateChanged = "dateChanged",
        CarMissing = "carMissing", DriverUnavailable = "driverUnavailable";

    public static readonly string[] All =
        [NotPlanned, Own, Saved, Asked, Free, PartlyBooked, Booked, Confirmed, DateChanged, CarMissing, DriverUnavailable];
}

public static class TripReminderRules
{
    public const int NoReplyHours = 24, WindowHours = 48;
    public const int DaysBeforeStart = 3, StartsInHourIst = 9, TodayHourIst = 7, MarkCompleteHourIst = 10, AutoCompleteDays = 7;
    public const int TravelEveHourIst = 18;

    // The one clock: every shortlist and enquiry reminder goes out once a morning at this IST time (08:00 IST, owner decision 2026-11-12).
    public const int MorningHourIst = 8, MorningMinuteIst = 0, CatchUpEndHourIst = 12;

    // A host is reminded only when the enquiry is at least this old at run time (the traveller side waits TravellerMinAgeHours).
    public const int HostMinAgeHours = 12;
    // The traveller's first reminder is the next morning run that is at least this many hours after the action (add or enquiry).
    public const int TravellerMinAgeHours = 3;
    // The final push is only for rows that ended in the last days; older unannounced rows are stamped by the daily purge.
    public const int FinalWindowDays = 2;
    public const int SentShortlistRetentionDays = 30;

    // No finished run for today and the catch-up window (until 12:00 IST) is over: ops must be alerted.
    public static bool RunMissed(DateTime nowUtc, bool todayFinished)
        => !todayFinished && nowUtc >= IstTime.AtUtc(IstTime.TodayIst(nowUtc), CatchUpEndHourIst);

    public static DateTime MorningDueUtc(DateOnly dateIst) => MorningDueUtc(dateIst, MorningHourIst, MorningMinuteIst);
    public static DateTime MorningDueUtc(DateOnly dateIst, int hour, int minute) => IstTime.AtUtc(dateIst, hour, minute);

    public static DateTime FirstTravellerMorningUtc(DateTime actionUtc)
    {
        var due = MorningDueUtc(IstTime.TodayIst(actionUtc));
        while (actionUtc >= due.AddHours(-TravellerMinAgeHours)) due = due.AddDays(1);
        return due;
    }

    public static DateTime NextMorningUtc(DateTime nowUtc) => NextMorningUtc(nowUtc, MorningHourIst, MorningMinuteIst);
    public static DateTime NextMorningUtc(DateTime nowUtc, int hour, int minute)
    {
        var today = IstTime.TodayIst(nowUtc);
        var due = MorningDueUtc(today, hour, minute);
        return due > nowUtc ? due : MorningDueUtc(today.AddDays(1), hour, minute);
    }

    // Run (or catch up after a restart) only from the morning time until 12:00 IST, and only once per IST date: never in the afternoon.
    public static bool ShouldRunMorning(DateTime nowUtc, bool todayFinished) => ShouldRunMorning(nowUtc, todayFinished, MorningHourIst, MorningMinuteIst);
    public static bool ShouldRunMorning(DateTime nowUtc, bool todayFinished, int hour, int minute)
    {
        var today = IstTime.TodayIst(nowUtc);
        return !todayFinished && nowUtc >= MorningDueUtc(today, hour, minute) && nowUtc < IstTime.AtUtc(today, CatchUpEndHourIst);
    }

    public static string TravellerKey(Guid userId, DateOnly dayIst) => $"rem:t:{userId:N}:{dayIst:yyyyMMdd}";
    public static string HostKey(Guid userId, DateOnly dayIst) => $"rem:h:{userId:N}:{dayIst:yyyyMMdd}";

    public static DateTime StartsInDueUtc(DateOnly start) => TripExecutionRules.IstMidnightUtc(start.AddDays(-DaysBeforeStart)).AddHours(StartsInHourIst);
    public static DateTime TravelEveDueUtc(DateOnly travelDate) => TripExecutionRules.IstMidnightUtc(travelDate.AddDays(-1)).AddHours(TravelEveHourIst);

    // The eve only (18:00 to 24:00 IST): a "Tomorrow" push never goes out on the travel day itself.
    public static bool TravelEveInWindow(DateOnly travelDate, DateTime nowUtc) => IstTime.InEveWindow(travelDate, nowUtc, TravelEveHourIst);
    public static DateTime TodayDueUtc(DateOnly start) => TripExecutionRules.IstMidnightUtc(start).AddHours(TodayHourIst);
    public static DateTime MarkCompleteDueUtc(DateOnly end) => TripExecutionRules.IstMidnightUtc(end.AddDays(1)).AddHours(MarkCompleteHourIst);

    // A reminder is attempted only inside [due, due + 48 h).
    public static bool InWindow(DateTime dueUtc, DateTime nowUtc) => nowUtc >= dueUtc && nowUtc < dueUtc.AddHours(WindowHours);

    // d3 keeps the 48 h catch-up (its body recomputes the days left); d0 and done speak of one IST day and close with it.
    public static bool StartsInOpen(DateOnly start, DateTime nowUtc) => InWindow(StartsInDueUtc(start), nowUtc);
    public static bool TodayOpen(DateOnly start, DateTime nowUtc)
        => IstTime.InWindow(TodayDueUtc(start), IstTime.IstMidnightUtc(start.AddDays(1)), nowUtc);
    public static bool MarkCompleteOpen(DateOnly end, DateTime nowUtc)
        => IstTime.InWindow(MarkCompleteDueUtc(end), IstTime.IstMidnightUtc(end.AddDays(2)), nowUtc);

    // The dates whose reminder window is open now (a few days around today covers every window above).
    private const int DateScanDays = DaysBeforeStart + 3;
    public static DateOnly[] StartsInOpenDates(DateTime nowUtc) => IstTime.DatesWhere(nowUtc, DateScanDays, DateScanDays, StartsInOpen);
    public static DateOnly[] TodayOpenDates(DateTime nowUtc) => IstTime.DatesWhere(nowUtc, DateScanDays, DateScanDays, TodayOpen);
    public static DateOnly[] MarkCompleteOpenDates(DateTime nowUtc) => IstTime.DatesWhere(nowUtc, DateScanDays, DateScanDays, MarkCompleteOpen);

    public static bool AutoCompleteDue(DateOnly end, DateOnly todayIst) => end.AddDays(AutoCompleteDays) <= todayIst;
    public static bool IsRunning(Trip t, DateOnly todayIst) => t.StartDate is { } s && t.EndDate is { } e && s <= todayIst && todayIst <= e;
    // A trip with no dates can be completed any time; a dated one from its first day (running or after).
    public static bool CanComplete(Trip t, DateOnly todayIst) => t.StartDate is not { } s || todayIst >= s;

    public static int DaysLeft(DateOnly start, DateOnly todayIst) => start.DayNumber - todayIst.DayNumber;

    public static bool ProblemAllowed(Trip t, DateOnly todayIst) => t.StartDate is { } s && t.EndDate is { } e && s <= todayIst && todayIst <= e.AddDays(1);

    public static string StartsInKey(Guid tripId, DateOnly start) => $"d3:{tripId}:{start:yyyyMMdd}";
    public static string TodayKey(Guid tripId, DateOnly start) => $"d0:{tripId}:{start:yyyyMMdd}";
    // The members' claims are separate from the owner's: a muted owner stays unclaimed while his members are reminded.
    public static string StartsInMembersKey(Guid tripId, DateOnly start) => $"d3m:{tripId}:{start:yyyyMMdd}";
    public static string TodayMembersKey(Guid tripId, DateOnly start) => $"d0m:{tripId}:{start:yyyyMMdd}";
    public static string MarkCompleteKey(Guid tripId, DateOnly end) => $"done:{tripId}:{end:yyyyMMdd}";
    public static string TravelEveKey(Guid tripId, DateOnly travelDate) => $"trv:{tripId}:{travelDate:yyyyMMdd}";

    // "Haridwar" | "Haridwar → Badrinath", cut to max with "…".
    public static string RouteTitle(IReadOnlyList<string> cities, int max = 40)
    {
        if (cities.Count == 1) return cities[0];
        var text = string.Join(" → ", cities);
        return text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
    }

    // "Pickup 8:30 am. Tap for the driver's number." when a booked local taxi of day 1 has a pickup time, else
    // "Tap for your bookings." Journey cars are never day 1; their pickup goes out in the travel-eve push.
    public static string TodayBody(IReadOnlyList<TripEnquiry> enquiries, DateOnly start)
    {
        var time = enquiries
            .Where(e => e.Kind == TripEnquiryKinds.Taxi && TripEnquiryStatuses.IsBooked(e.Status)
                && !TripSegmentRows.IsSegment(e) && e.CheckIn == start)
            .OrderBy(e => e.CheckIn)
            .Select(e => TripEnquiryText.TimeText(e.PickupTime))
            .FirstOrDefault(t => t != null);
        return time != null ? $"Pickup {time}. Tap for the driver's number." : "Tap for your bookings.";
    }

}

// A Problem on day D fails only the nights/days >= D of a multi-night booking; earlier ones were used and stay booked.
// Plan mutates e in place: it becomes the kept (shrunk) row, or the failed row when nothing before D is kept.
public static class TripProblemSplit
{
    private static DateOnly DateOf(DateOnly start, int day) => start.AddDays(day - 1);

    // False = the booking has no night/day on or after D, so there is nothing to fail.
    public static bool Affects(TripEnquiry e, DateOnly start, int day)
    {
        if (e.Kind == TripEnquiryKinds.Taxi) return TaxiDays(e, start).Any(x => x.PlanDay >= day);
        return e.CheckOut is not { } checkOut || DateOf(start, day) < checkOut;
    }

    public static (TripEnquiry? Kept, TripEnquiry Failed) Plan(TripEnquiry e, DateOnly start, int day, DateTime nowUtc)
        => e.Kind == TripEnquiryKinds.Taxi ? PlanTaxi(e, start, day, nowUtc) : PlanStay(e, start, day, nowUtc);

    private static (TripEnquiry? Kept, TripEnquiry Failed) PlanStay(TripEnquiry e, DateOnly start, int day, DateTime nowUtc)
    {
        var failReason = TripProblemKinds.FailReasonOf(TripProblemKinds.HostNoRoom);
        var date = DateOf(start, day);
        if (e.CheckIn is not { } checkIn || e.CheckOut is not { } checkOut || date <= checkIn || date >= checkOut)
            return (null, FailWhole(e, failReason, nowUtc));

        var total = checkOut.DayNumber - checkIn.DayNumber;
        var kept = date.DayNumber - checkIn.DayNumber;
        var keptTotal = e.AgreedTotal is { } agreed ? Share(agreed, kept, total) : (int?)null;

        var failed = CloneFor(e, nowUtc);
        failed.Day = (short)day;
        failed.CheckIn = date;
        failed.CheckOut = checkOut;
        failed.AgreedTotal = e.AgreedTotal is { } all && keptTotal is { } k ? all - k : null;
        failed.Status = TripEnquiryStatuses.Failed;
        failed.FailReason = failReason;

        e.CheckOut = date;
        e.AgreedTotal = keptTotal;
        e.UpdatedAt = nowUtc;
        RebuildContext(e, d => d >= checkIn && d < date, (ctx, a, b) => TripEnquiryText.Build(ctx, a, b, b.DayNumber - a.DayNumber > 1));
        RebuildContext(failed, d => d >= date && d < checkOut, (ctx, a, b) => TripEnquiryText.Build(ctx, a, b, b.DayNumber - a.DayNumber > 1));
        return (e, failed);
    }

    // The row's context keeps only the days it still covers, and its text follows its own dates.
    private static void RebuildContext(TripEnquiry row, Func<DateOnly, bool> covers, Func<TripEnquiryContext, DateOnly, DateOnly, string> text)
    {
        if (string.IsNullOrWhiteSpace(row.ContextJson) || row.CheckIn is not { } checkIn || row.CheckOut is not { } checkOut) return;
        try
        {
            var ctx = JsonSerializer.Deserialize<TripEnquiryContext>(row.ContextJson, TripJson.Options);
            if (ctx == null) return;
            ctx.Days = ctx.Days.Where(d => d.Date is not { } x || covers(x)).ToList();
            ctx.Text = text(ctx, checkIn, checkOut);
            row.ContextJson = JsonSerializer.Serialize(ctx, TripJson.Options);
        }
        catch (JsonException) { }
    }

    // The accepted terms as they stand after the split: same rooms and terms, the kept nights and total.
    public static TripOffer ShrinkAcceptedOffer(TripOffer accepted, TripEnquiry kept, DateTime nowUtc) => new()
    {
        Id = Guid.NewGuid(),
        TripEnquiryId = kept.Id,
        Kind = accepted.Kind,
        SenderUserId = accepted.SenderUserId,
        CheckIn = kept.CheckIn,
        CheckOut = kept.CheckOut,
        LinesJson = accepted.LinesJson,
        Nights = (short)TripExecutionRules.Nights(kept.CheckIn, kept.CheckOut),
        Total = kept.AgreedTotal ?? accepted.Total,
        Inclusions = accepted.Inclusions,
        BalanceNote = accepted.BalanceNote,
        CancellationText = accepted.CancellationText,
        GstInvoice = accepted.GstInvoice,
        Note = accepted.Note,
        Adults = accepted.Adults,
        Kids = accepted.Kids,
        ValidUntil = accepted.ValidUntil,
        Status = TripOfferStatuses.Accepted,
        RespondedAt = nowUtc,
        CreatedAt = nowUtc,
    };

    // Day numbers in DaysJson are the plan's at send time; the row covers CheckIn + (d - first), so the plan day is found by date.
    private static (TripEnquiry? Kept, TripEnquiry Failed) PlanTaxi(TripEnquiry e, DateOnly start, int day, DateTime nowUtc)
    {
        var failReason = TripProblemKinds.FailReasonOf(TripProblemKinds.DriverNoShow);
        var days = TaxiDays(e, start);
        var keptDays = days.Where(x => x.PlanDay < day).ToList();
        var failedDays = days.Where(x => x.PlanDay >= day).ToList();
        if (keptDays.Count == 0 || failedDays.Count == 0) return (null, FailWhole(e, failReason, nowUtc));

        var first = days[0].Stored;
        var firstDate = e.CheckIn ?? DateOf(start, days[0].PlanDay);
        var failed = CloneFor(e, nowUtc);
        failed.DaysJson = JsonSerializer.Serialize(failedDays.Select(x => x.Stored));
        failed.Day = (short)failedDays[0].Stored;
        failed.CheckIn = firstDate.AddDays(failedDays[0].Stored - first);
        failed.CheckOut = firstDate.AddDays(failedDays[^1].Stored - first + 1);
        failed.AgreedFare = e.AgreedFare is { } fare ? fare - Share(fare, keptDays.Count, days.Count) : null;
        failed.Status = TripEnquiryStatuses.Failed;
        failed.FailReason = failReason;

        e.DaysJson = JsonSerializer.Serialize(keptDays.Select(x => x.Stored));
        e.CheckOut = firstDate.AddDays(keptDays[^1].Stored - first + 1);
        e.AgreedFare = e.AgreedFare is { } f ? Share(f, keptDays.Count, days.Count) : null;
        e.UpdatedAt = nowUtc;
        var keptDates = keptDays.Select(x => firstDate.AddDays(x.Stored - first)).ToHashSet();
        var failedDates = failedDays.Select(x => firstDate.AddDays(x.Stored - first)).ToHashSet();
        RebuildContext(e, keptDates.Contains, TripEnquiryText.BuildLead);
        RebuildContext(failed, failedDates.Contains, TripEnquiryText.BuildLead);
        return (e, failed);
    }

    private static List<(int Stored, int PlanDay)> TaxiDays(TripEnquiry e, DateOnly start)
    {
        var stored = new List<int>();
        if (!string.IsNullOrWhiteSpace(e.DaysJson))
        {
            try { stored.AddRange(JsonSerializer.Deserialize<int[]>(e.DaysJson) ?? []); }
            catch (JsonException) { }
        }
        if (stored.Count == 0 && e.CheckIn is { } a)
        {
            var last = e.CheckOut?.AddDays(-1) ?? a;
            for (var d = a; d <= last; d = d.AddDays(1)) stored.Add(d.DayNumber - a.DayNumber + 1);
        }
        if (stored.Count == 0 && e.Day is { } one) stored.Add(one);
        stored = stored.Where(d => d >= 1).Distinct().OrderBy(d => d).ToList();
        if (stored.Count == 0) return [];

        var first = stored[0];
        return stored
            .Select(d => (d, e.CheckIn is { } checkIn ? checkIn.AddDays(d - first).DayNumber - start.DayNumber + 1 : d))
            .ToList();
    }

    private static int Share(int amount, int part, int whole) => MoneySplit.ProRata(amount, part, whole);

    private static TripEnquiry FailWhole(TripEnquiry e, string? failReason, DateTime nowUtc)
    {
        e.Status = TripEnquiryStatuses.Failed;
        e.FailReason = failReason;
        e.UpdatedAt = nowUtc;
        return e;
    }

    private static TripEnquiry CloneFor(TripEnquiry e, DateTime nowUtc) => new()
    {
        Id = Guid.NewGuid(),
        TripId = e.TripId,
        TravellerUserId = e.TravellerUserId,
        OwnerUserId = e.OwnerUserId,
        Kind = e.Kind,
        ListingId = e.ListingId,
        ListingName = e.ListingName,
        ListingLatitude = e.ListingLatitude,
        ListingLongitude = e.ListingLongitude,
        ConversationId = e.ConversationId,
        ContextJson = e.ContextJson,
        ExpiresAt = e.ExpiresAt,
        ListedRateSnapshot = e.ListedRateSnapshot,
        DriverFare = e.DriverFare,
        TollExtra = e.TollExtra,
        PickupTime = e.PickupTime,
        PickupPlace = e.PickupPlace,
        BookedByTravellerAt = e.BookedByTravellerAt,
        CreatedAt = nowUtc,
        UpdatedAt = nowUtc,
    };
}
