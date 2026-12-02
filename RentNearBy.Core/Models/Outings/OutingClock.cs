namespace RentNearBy.Core.Models.Outings;

// Every date fact of an outing. Pure: the caller passes "now". All days are IST days.
public static class OutingClock
{
    // Exact plan: the IST midnight after the leaving day.
    public static DateTime EndsAtExact(DateOnly endDate) => IstTime.IstMidnightUtc(endDate.AddDays(1));

    // Rough plan: the IST midnight after the last day of the window.
    public static DateTime EndsAtRough(DateOnly windowUntil) => IstTime.IstMidnightUtc(windowUntil.AddDays(1));

    // Event: the IST midnight after the event's IST day.
    public static DateTime EndsAtEvent(DateTime eventAtUtc) => IstTime.IstMidnightUtc(EventDate(eventAtUtc).AddDays(1));

    // Month-end safe: Jan 31 + 1 month = the last day of February.
    public static DateOnly WindowUntil(DateOnly createdIst, int months) => createdIst.AddMonths(months);

    public static DateOnly WindowUntil(DateTime nowUtc, int months) => WindowUntil(IstTime.TodayIst(nowUtc), months);

    public static DateOnly EventDate(DateTime eventAtUtc) => IstTime.TodayIst(eventAtUtc.ToUniversalTime());

    public static int Nights(DateOnly startDate, DateOnly endDate) => endDate.DayNumber - startDate.DayNumber;

    public static bool IsValidExactRange(DateOnly startDate, DateOnly endDate, DateOnly todayIst)
        => startDate >= todayIst
           && startDate <= todayIst.AddDays(OutingLimits.ExactStartAheadDays)
           && Nights(startDate, endDate) is >= 0 and <= OutingLimits.MaxNights;

    public static bool IsValidWindow(int months) => months is >= OutingLimits.WindowMonthsMin and <= OutingLimits.WindowMonthsMax;

    public static bool IsValidEventTime(DateTime eventAtUtc, DateTime nowUtc)
    {
        var at = eventAtUtc.ToUniversalTime();
        return at >= nowUtc.AddMinutes(OutingLimits.EventMinLeadMinutes) && at <= nowUtc.AddDays(OutingLimits.EventAheadDays);
    }

    // Manual day label of a place: 1..(nights + 1) of an exact plan; a rough plan and an event have no days.
    public static bool IsValidDay(int day, string? dateMode, DateOnly? startDate, DateOnly? endDate)
        => dateMode == OutingDateModes.Exact && startDate is { } s && endDate is { } e
           && day >= 1 && day <= Nights(s, e) + 1 && day <= OutingLimits.MaxDayNumber;

    public static bool IsActive(string state, DateTime endsAtUtc, DateTime nowUtc) => state == OutingStates.Active && endsAtUtc > nowUtc;

    // Owner "complete": after the start day of an exact plan, after the event time; never for a rough plan.
    public static bool CanComplete(string kind, string? dateMode, DateOnly? startDate, DateTime? eventAtUtc, DateTime nowUtc)
    {
        if (kind == OutingKinds.Event) return eventAtUtc is { } at && at.ToUniversalTime() <= nowUtc;
        return dateMode == OutingDateModes.Exact && startDate is { } s && s <= IstTime.TodayIst(nowUtc);
    }

    // The room of a completed outing stays open this long after CompletedAt.
    public static DateTime ChatOpenUntil(DateTime completedAtUtc) => completedAtUtc + OutingLimits.ChatAfterEnd;

    public static DateTime InviteCodeExpiresAt(DateTime nowUtc) => nowUtc + OutingLimits.InviteLinkLife;

    // Rolling 24 h caps: when the next action is allowed, given the oldest counted time. Null = now.
    public static DateTime? AvailableAt(DateTime? oldestCountedUtc, int used, int max, DateTime nowUtc)
    {
        if (used < max || oldestCountedUtc is not { } oldest) return null;
        var at = oldest.AddHours(24);
        return at > nowUtc ? at : null;
    }

    // PersonLiteDto.activeLine from UserProfiles.LastActiveDate (IST day, never finer).
    public const string ActiveToday = "active today";
    public const string ActiveThisWeek = "active this week";

    public static string? ActiveLine(DateOnly? lastActiveDate, DateOnly todayIst)
    {
        if (lastActiveDate is not { } d) return null;
        var days = todayIst.DayNumber - d.DayNumber;
        return days <= 0 ? ActiveToday : days < 7 ? ActiveThisWeek : null;
    }

    // Age in whole years from the stored birth month and year (the day is never stored).
    public static int Age(int birthYear, int birthMonth, DateOnly todayIst)
        => ((todayIst.Year * 12 + todayIst.Month) - (birthYear * 12 + birthMonth)) / 12;
}
