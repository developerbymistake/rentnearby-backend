namespace RentNearBy.Core.Models.Outings;

// What one run does for the owner of a trip: which keys it claims and which push it would send (null = nothing to do).
// The push goes out only when something is still missing; the claim stays either way.
public sealed record HeadsUpStep(bool ClaimFirst, bool ClaimSecond, string? Type)
{
    public static readonly HeadsUpStep Nothing = new(false, false, null);
}

// The 15 day and 7 day pushes (trip reminders contract 3.2). All days are IST days.
public static class TripHeadsUpRules
{
    public const int FirstDays = 15, SecondDays = 7;
    // Nothing goes out below 5 days, so neither push lands next to the 3 day reminder.
    public const int FloorDays = 5;
    // A first push this late also closes the 7 day one: the two are never within two days of each other.
    public const int FirstClosesSecondDays = 9;
    public const int FromHourIst = 9, ToHourIst = 12;

    public static bool InHours(DateTime nowUtc)
    {
        var time = IstTime.TimeOfDayIst(nowUtc);
        return time >= TimeSpan.FromHours(FromHourIst) && time < TimeSpan.FromHours(ToHourIst);
    }

    public static DateOnly FromDate(DateOnly todayIst) => todayIst.AddDays(FloorDays);
    public static DateOnly ToDate(DateOnly todayIst) => todayIst.AddDays(FirstDays);
    public static DateOnly SecondDate(DateOnly todayIst) => todayIst.AddDays(SecondDays);

    // "The next morning": a trip made today (IST) waits for tomorrow.
    public static DateTime CreatedBeforeUtc(DateOnly todayIst) => IstTime.IstMidnightUtc(todayIst);

    // The keys carry the start date, so a moved date arms them again.
    public static string FirstKey(Guid tripId, DateOnly start) => $"d15:{tripId}:{start:yyyyMMdd}";
    public static string MembersKey(Guid tripId, DateOnly start) => $"d15m:{tripId}:{start:yyyyMMdd}";
    public static string SecondKey(Guid tripId, DateOnly start) => $"d7:{tripId}:{start:yyyyMMdd}";

    public static HeadsUpStep OwnerStep(int daysLeft, bool firstClaimed, bool secondClaimed)
    {
        if (daysLeft < FloorDays || daysLeft > FirstDays) return HeadsUpStep.Nothing;
        if (!firstClaimed)
            return new(true, daysLeft <= FirstClosesSecondDays && !secondClaimed, NotificationTypes.TripStartsIn15Days);
        if (daysLeft <= SecondDays && !secondClaimed) return new(false, true, NotificationTypes.TripStartsIn7Days);
        return HeadsUpStep.Nothing;
    }
}
