using System.Globalization;
using System.Text.RegularExpressions;
using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Models;

public static class JourneyStatuses
{
    public const string Ready = "Ready";
    public const string DriverUnavailable = "DriverUnavailable";
    public const string NotAsked = "NotAsked";
    public const string Completed = "Completed";

    public static readonly string[] All = [Ready, DriverUnavailable, NotAsked, Completed];
    public const string SqlList = "('Ready','DriverUnavailable','NotAsked','Completed')";
}

public static class JourneyLegStatuses
{
    public const string Free = "Free";
    public const string NotFree = "NotFree";
    public const string NoAnswer = "NoAnswer";
    public const string Unknown = "Unknown";

    public static readonly string[] All = [Free, NotFree, NoAnswer, Unknown];
    public const string SqlList = "('Free','NotFree','NoAnswer','Unknown')";
}

public static class JourneyErrorTypes
{
    public const string JourneyNotFound = "JourneyNotFound";
    public const string JourneyLimitReached = "JourneyLimitReached";
    public const string DriverNotOnLeg = "DriverNotOnLeg";
    public const string ConcurrentUpdate = "CONCURRENT_UPDATE";
    public const string JourneyInTrip = "JourneyInTrip";
    public const string JourneyNotInPlan = "JourneyNotInPlan";
    public const string RouteMismatch = "RouteMismatch";
}

public static class JourneyRules
{
    public const int MaxLive = 20, MaxLegs = 3, Backups = 2, MaxAskTaxis = 3, MaxAskPerLeg = 3;
    public const int RefreshPerWindow = 30, MaxDaysAhead = 365, MaxPeople = 12, NameMax = 80;
    public static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan IstOffset = TimeSpan.FromMinutes(330);

    public static DateOnly TodayIst(DateTime nowUtc) => DateOnly.FromDateTime(nowUtc + IstOffset);

    public static bool IsTravelDate(DateOnly date, DateOnly today)
        => date >= today && date <= today.AddDays(MaxDaysAhead);

    public static string LegStatusOf(TripEnquiry e) => e.Status switch
    {
        TripEnquiryStatuses.FareSent or TripEnquiryStatuses.BookedByTraveller
            or TripEnquiryStatuses.ConfirmedByBoth => JourneyLegStatuses.Free,
        TripEnquiryStatuses.NotAvailable or TripEnquiryStatuses.Declined or TripEnquiryStatuses.Failed => JourneyLegStatuses.NotFree,
        TripEnquiryStatuses.Asked or TripEnquiryStatuses.Offered or TripEnquiryStatuses.Countered => JourneyLegStatuses.NoAnswer,
        _ => JourneyLegStatuses.Unknown,
    };

    // The fare the driver answered with; only meaningful for a Free leg.
    public static int? QuotedFareOf(TripEnquiry e) => LegStatusOf(e) == JourneyLegStatuses.Free ? e.AgreedFare ?? e.DriverFare : null;

    // Never returns Completed: a completed journey is left alone by every caller.
    // bookedLegs: cars booked in a trip; a paused driver there keeps the booking, so it never makes the journey DriverUnavailable.
    public static string JourneyStatusOf(IEnumerable<SavedJourneyLeg> legs, IReadOnlySet<int>? bookedLegs = null)
    {
        var list = legs as IReadOnlyCollection<SavedJourneyLeg> ?? legs.ToList();
        if (list.Any(l => !l.DriverAvailable && bookedLegs?.Contains(l.LegIndex) != true)) return JourneyStatuses.DriverUnavailable;
        if (list.All(l => l.LastEnquiryId == null)) return JourneyStatuses.NotAsked;
        return JourneyStatuses.Ready;
    }

    // Dedupe keys stay under the 80 characters of TripPushLog.DedupeKey (Guid "N" form).
    public static string PausedKey(Guid journeyId, Guid taxiId) => $"jrn:p:{journeyId:N}:{taxiId:N}";
    public static string BackKey(Guid journeyId, Guid taxiId, DateOnly day)
        => $"jrn:b:{journeyId:N}:{taxiId:N}:{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
    public static string EveKey(Guid journeyId) => $"jrn:e:{journeyId:N}";
}

public static partial class JourneyLeadText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"^Car (\d) of (\d):", RegexOptions.CultureInvariant)]
    private static partial Regex CarPrefix();

    public static string People(int people) => people == 1 ? "1 person" : $"{people} people";

    // cars > 1: the group needs several vehicles of this driver's size ("5 people, 2 cars").
    public static string Build(
        string fromName, string toName, DateOnly date, int people, int carIndex, int carOf, string? comesFrom, int cars = 1)
    {
        var group = cars > 1 ? $"{People(people)}, {cars} cars" : People(people);
        var trip = $"{fromName} to {toName}, {date.ToString("dd MMM", Inv)}, {group}.";
        if (carOf <= 1) return trip;
        var text = $"Car {carIndex} of {carOf}: {trip}";
        if (!string.IsNullOrWhiteSpace(comesFrom)) text += $" Comes from {comesFrom} with another driver.";
        return text;
    }

    // "Haridwar · car 2 of 2", at most 80 characters (the place name gives way).
    public static string PickupPlace(string fromName, int carIndex, int carOf)
    {
        const int max = TripExecutionRules.MaxTextLen;
        if (carOf <= 1) return Cut(fromName, max);
        var suffix = $" · car {carIndex} of {carOf}";
        return Cut(fromName, max - suffix.Length) + suffix;
    }

    public static bool TryParseCar(string? text, out int carIndex, out int carOf)
    {
        carIndex = 0;
        carOf = 0;
        if (string.IsNullOrEmpty(text)) return false;
        var m = CarPrefix().Match(text);
        if (!m.Success) return false;
        carIndex = int.Parse(m.Groups[1].Value, Inv);
        carOf = int.Parse(m.Groups[2].Value, Inv);
        return true;
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd();
}

public static class JourneyNotificationTypes
{
    public const string JourneyDriverPaused = "JourneyDriverPaused";
    public const string JourneyDriverBack = "JourneyDriverBack";
    public const string JourneyDayBefore = "JourneyDayBefore";
}

public static class JourneyNotifications
{
    public const string Route = "/my-journeys";

    // A journey linked to a trip opens the trip plan; a free journey opens My journeys.
    public static NotificationEvent DriverPaused(
        Guid userId, Guid journeyId, string driverName, string from, string to, string? backupName, Guid? tripId = null)
        => Make(userId, journeyId, JourneyNotificationTypes.JourneyDriverPaused, "A driver is unavailable",
            string.IsNullOrWhiteSpace(backupName)
                ? $"{driverName} paused his taxi for {from} to {to}. Open the journey to pick another driver."
                : $"{driverName} paused his taxi for {from} to {to}. Backup ready: {backupName}.", tripId);

    public static NotificationEvent DriverBack(Guid userId, Guid journeyId, string driverName, string from, string to, Guid? tripId = null)
        => Make(userId, journeyId, JourneyNotificationTypes.JourneyDriverBack, "Driver available again",
            $"{driverName} is back for {from} to {to}.", tripId);

    public static NotificationEvent DayBefore(Guid userId, Guid journeyId, string from, string to, int notAsked)
        => Make(userId, journeyId, JourneyNotificationTypes.JourneyDayBefore, "Your journey is tomorrow",
            notAsked > 0
                ? $"{from} to {to}. {notAsked} {(notAsked == 1 ? "driver" : "drivers")} not asked yet."
                : $"{from} to {to}. All drivers answered.");

    private static NotificationEvent Make(Guid userId, Guid journeyId, string type, string title, string body, Guid? tripId = null) => new()
    {
        Id = Guid.NewGuid(),
        TargetUserId = userId,
        Type = type,
        Title = title,
        Body = body,
        ActionRoute = tripId == null ? Route : UserNotificationRoutes.TripPlan,
        ActionArgumentsJson = tripId is { } t
            ? $"{{\"tripId\":\"{t}\",\"journeyId\":\"{journeyId}\"}}"
            : $"{{\"journeyId\":\"{journeyId}\"}}",
        CreatedAt = DateTime.UtcNow,
    };
}
