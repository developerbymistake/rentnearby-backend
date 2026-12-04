using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models;

// One push with its inbox row, as plain values (code that may not touch the entities uses only this). Key is the dedupe key:
// unique per notification and type, at most 120 characters. Data = extra FCM data entries. DueAtUtc holds the push back.
public sealed record InboxPushSpec(
    Guid UserId, string Type, string Key, string Title, string Body, string? Route, string? ArgsJson,
    DateTime? ExpiresAtUtc = null, DateTime? DueAtUtc = null, IReadOnlyDictionary<string, string>? Data = null)
{
    // The inbox row with a new id, for InboxPush.Stage (pass Key and Data to it).
    public NotificationEvent ToEvent(DateTime nowUtc) => new()
    {
        Id = Guid.NewGuid(),
        TargetUserId = UserId,
        Type = Type,
        Title = Title,
        Body = Body,
        ActionRoute = Route,
        ActionArgumentsJson = ArgsJson,
        CreatedAt = nowUtc,
    };
}

// Dedupe keys of the notification pass.
public static class InboxPushKeys
{
    private static string N(Guid id) => id.ToString("N");
    private static long Minute(DateTime nowUtc) => OutingPushKeys.Bucket(nowUtc, 60);

    // The inbox row id of a StageOnceAsync row: the same key always maps to the same row.
    public static Guid RowId(string key)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes("bakhli:inbox-push:" + key));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    public static string MemberLeft(Guid tripId, Guid userId, DateTime nowUtc) => $"planleft:{N(tripId)}:{N(userId)}:{Minute(nowUtc)}";
    public static string PlanHiddenOwner(Guid tripId, DateTime nowUtc) => $"planhidown:{N(tripId)}:{Minute(nowUtc)}";
    // The same text as the TripPushLog key of the share (TripOwnerHandlers.ShareKey).
    public static string HostShared(Guid enquiryId) => $"share:{enquiryId}";
    public static string TravellerEve(string sourceType, Guid sourceId, DateOnly date)
        => $"trvleve:{sourceType}:{N(sourceId)}:{date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
    public static string StayRemoved(Guid stayId) => $"stayremoved:{N(stayId)}";
    public static string TaxiRemoved(Guid taxiId) => $"taxiremoved:{N(taxiId)}";
    public static string JobClosed(Guid jobId) => $"jobclosed:{N(jobId)}";
    public static string JobRemoved(Guid jobId) => $"jobremoved:{N(jobId)}";
    public static string Report(Guid listingId, Guid reportId) => $"report:{N(listingId)}:{N(reportId)}";
    public static string Chat(Guid messageId) => $"chatmsg:{N(messageId)}";
    public static string BroadcastPage(Guid broadcastId, int page) => $"bc:{N(broadcastId)}:{page}";

    // Change request / price proposal reminders and lapses (also TripPushLog keys, at most 80 characters).
    public static string ChangeNudge(Guid offerId) => $"chgnudge:{N(offerId)}";
    public static string CounterNudge(Guid offerId) => $"cntnudge:{N(offerId)}";
    public static string OfferLapsedOwner(Guid offerId) => $"offerexp:{N(offerId)}:o";
    public static string OfferLapsedTraveller(Guid offerId) => $"offerexp:{N(offerId)}:t";
}

// Route arguments of the notification pass.
public static class InboxPushArgs
{
    public const string Empty = "{}";

    private static string Json(params (string Key, string Value)[] pairs) => JsonSerializer.Serialize(pairs.ToDictionary(p => p.Key, p => p.Value));

    // /outing, /trip-plan, /trip-taxi-status.
    public static string Trip(Guid tripId) => Json(("tripId", tripId.ToString()));

    // bucket: TripMyBuckets.
    public static string MyEnquiries(Guid enquiryId, string bucket) => Json(("enquiryId", enquiryId.ToString()), ("bucket", bucket));

    public static string ListingReports(Guid listingId, string listingType, string title)
        => Json(("listingId", listingId.ToString()), ("listingType", listingType), ("title", title));
}

// Words, route, args and key of every new notification with an inbox row. Never a phone number or a UPI id.
public static class InboxPushCopy
{
    // TaxiSelectionMissed goes through TaxiPushWriter / TaxiRequestNotifications (route /taxi-requests): only its words are here.
    public const string SelectionMissedTitle = "Selection ended";
    public const string SelectionMissedBody = "You did not confirm in time.";

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    // kind = Trips.Kind (OutingKinds).
    public static InboxPushSpec MemberLeft(Guid ownerId, Guid tripId, Guid memberUserId, string kind, string? memberName, DateTime nowUtc)
        => new(ownerId, NotificationTypes.TripMemberLeft, InboxPushKeys.MemberLeft(tripId, memberUserId, nowUtc),
            "A member left", $"{OutingPushCopy.First(memberName)} left your {OutingPushCopy.KindWord(kind)}.",
            OutingRoutes.Outing, InboxPushArgs.Trip(tripId));

    public static InboxPushSpec PlanHiddenOwner(Guid ownerId, Guid tripId, string kind, DateTime nowUtc)
        => new(ownerId, NotificationTypes.PlanHiddenOwner, InboxPushKeys.PlanHiddenOwner(tripId, nowUtc),
            $"Your {OutingPushCopy.KindWord(kind)} was hidden", "Bakhli hid it. Others cannot see it.",
            OutingRoutes.Outing, InboxPushArgs.Trip(tripId));

    public static InboxPushSpec HostShared(Guid travellerId, Guid enquiryId, string? stayName, string bucket)
        => new(travellerId, NotificationTypes.TripHostShared, InboxPushKeys.HostShared(enquiryId),
            $"{Or(stayName, "Your stay")} shared contact details", "Open your booking to see them.",
            UserNotificationRoutes.MyEnquiries, InboxPushArgs.MyEnquiries(enquiryId, bucket));

    // date = the check-in day (tomorrow); the push is dropped after IST midnight that starts it.
    public static InboxPushSpec CheckInTomorrow(Guid travellerId, string sourceType, Guid enquiryId, DateOnly date, string? stayName)
        => new(travellerId, NotificationTypes.TravellerBookingTomorrow, InboxPushKeys.TravellerEve(sourceType, enquiryId, date),
            "Check-in tomorrow", Or(stayName, "Your stay"),
            UserNotificationRoutes.MyEnquiries, InboxPushArgs.MyEnquiries(enquiryId, TripMyBuckets.Booked), IstTime.IstMidnightUtc(date));

    // taxiBooking: a taxi request booking opens the taxi status, a trip lead opens the plan; without a trip the inbox opens.
    public static InboxPushSpec RideTomorrow(
        Guid travellerId, string sourceType, Guid sourceId, DateOnly date, string? pickupPlace, Guid? tripId, bool taxiBooking)
        => new(travellerId, NotificationTypes.TravellerBookingTomorrow, InboxPushKeys.TravellerEve(sourceType, sourceId, date),
            "Ride tomorrow",
            string.IsNullOrWhiteSpace(pickupPlace) ? "Your taxi is booked for tomorrow." : $"Pickup: {pickupPlace.Trim()}.",
            tripId is null ? UserNotificationRoutes.Notifications : taxiBooking ? UserNotificationRoutes.TripTaxiStatus : UserNotificationRoutes.TripPlan,
            tripId is { } t ? InboxPushArgs.Trip(t) : InboxPushArgs.Empty, IstTime.IstMidnightUtc(date));

    public static InboxPushSpec StayRemoved(Guid ownerId, Guid stayId)
        => new(ownerId, NotificationTypes.StayRemovedByAdmin, InboxPushKeys.StayRemoved(stayId),
            "Your stay was removed", "Bakhli removed it. Open enquiries and bookings are closed.",
            UserNotificationRoutes.MyStays, InboxPushArgs.Empty);

    public static InboxPushSpec TaxiRemoved(Guid driverId, Guid taxiId)
        => new(driverId, NotificationTypes.TaxiRemovedByAdmin, InboxPushKeys.TaxiRemoved(taxiId),
            "Your taxi was removed", "Bakhli removed it. Its bookings are cancelled.",
            UserNotificationRoutes.MyTaxi, InboxPushArgs.Empty);

    public static InboxPushSpec JobClosed(Guid ownerId, Guid jobId, string? role)
        => new(ownerId, NotificationTypes.StayJobClosedByAdmin, InboxPushKeys.JobClosed(jobId),
            "Your job post was closed", $"{Or(role, "Your job post")} by Bakhli.",
            UserNotificationRoutes.MyJobs, InboxPushArgs.Empty);

    public static InboxPushSpec JobRemoved(Guid ownerId, Guid jobId, string? role)
        => new(ownerId, NotificationTypes.StayJobRemovedByAdmin, InboxPushKeys.JobRemoved(jobId),
            "Your job post was removed", $"{Or(role, "Your job post")} by Bakhli.",
            UserNotificationRoutes.MyJobs, InboxPushArgs.Empty);

    // The words, title and body the report push has today.
    public static InboxPushSpec ListingReported(
        Guid ownerId, Guid listingId, Guid reportId, string listingType, string listingTitle, string reasonName)
        => new(ownerId, NotificationTypes.ListingReported, InboxPushKeys.Report(listingId, reportId),
            "Listing flagged for review", $"Your listing '{listingTitle}' was flagged: {reasonName}. Please review it to avoid removal.",
            UserNotificationRoutes.ListingReports, InboxPushArgs.ListingReports(listingId, listingType, listingTitle),
            Data: PushContract.ReportData(listingId, listingType, listingTitle));
}
