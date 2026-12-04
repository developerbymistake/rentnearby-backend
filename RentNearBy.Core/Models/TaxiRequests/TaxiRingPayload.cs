using System.Globalization;

namespace RentNearBy.Core.Models.TaxiRequests;

// What a ring says about a request. Never a name, phone or trip name (contract 10.1).
public sealed record TaxiRingSnapshot(
    DateOnly DateFrom,
    DateOnly DateTo,
    string? PickupName,
    IReadOnlyList<string> Cities,
    bool Pickup,
    bool Sightseeing,
    bool Drop,
    int Seats,
    int Travellers,
    DateTime? EventAt = null,
    string? EventPlace = null);

public sealed record TaxiRingEndParts(IReadOnlyDictionary<string, string> Data, string Title, string Body);

// Builds the data maps of push_ring.json and push_ring_end.json. Every value is a string.
public static class TaxiRingPayload
{
    public const string RingTitle = "New taxi request";
    public const string RingEndTitle = "Request closed";
    public const int MaxCitiesShown = 3;
    // G9: the receiver's own user id, so a device logged into another account stays silent.
    public const string DriverUserIdKey = "driverUserId";

    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-GB");

    public static Dictionary<string, string> Build(Guid offerId, Guid requestId, DateTime expiresAtUtc, DateTime sentAtUtc, int attempt, string ackToken,
        TaxiRingSnapshot snapshot, Guid driverUserId)
    {
        var sections = new List<string>(3);
        if (snapshot.Pickup) sections.Add("pickup");
        if (snapshot.Sightseeing) sections.Add("sightseeing");
        if (snapshot.Drop) sections.Add("drop");

        return new Dictionary<string, string>
        {
            ["notification_type"] = NotificationTypes.ToWireValue(NotificationTypes.TaxiRequestRing),
            ["kind"] = TaxiPushKinds.Ring,
            ["v"] = TaxiPushKinds.PayloadVersion,
            ["offerId"] = offerId.ToString("D"),
            ["requestId"] = requestId.ToString("D"),
            ["expiresAt"] = Instant(expiresAtUtc),
            ["sentAt"] = Instant(sentAtUtc),
            ["attempt"] = attempt.ToString(CultureInfo.InvariantCulture),
            ["ackToken"] = ackToken,
            ["title"] = RingTitle,
            ["line1"] = snapshot.EventAt is { } at ? EventLine(at) : DatesLine(snapshot.DateFrom, snapshot.DateTo),
            ["line2"] = snapshot.EventAt is not null
                ? EventRouteLine(snapshot.PickupName ?? snapshot.Cities.FirstOrDefault(), snapshot.EventPlace)
                : RouteLine(snapshot.PickupName, snapshot.Cities),
            ["line3"] = SeatsLine(snapshot.Seats, snapshot.Travellers),
            ["sections"] = string.Join(',', sections),
            ["action_route"] = UserNotificationRoutes.TaxiRequestRing,
            ["action_args_json"] = OfferArgs(offerId),
            [DriverUserIdKey] = driverUserId.ToString("D"),
        };
    }

    // Null when the reason has no ring end push.
    public static TaxiRingEndParts? BuildEnd(Guid offerId, Guid requestId, string reason)
    {
        var body = OfferEndReasons.RingEndBody(reason);
        if (body is null) return null;
        var data = new Dictionary<string, string>
        {
            ["notification_type"] = NotificationTypes.ToWireValue(NotificationTypes.TaxiRequestRingEnded),
            ["kind"] = TaxiPushKinds.RingEnd,
            ["v"] = TaxiPushKinds.PayloadVersion,
            ["offerId"] = offerId.ToString("D"),
            ["requestId"] = requestId.ToString("D"),
            ["reason"] = reason,
            ["action_route"] = UserNotificationRoutes.TaxiRequests,
            ["action_args_json"] = "{}",
        };
        return new TaxiRingEndParts(data, RingEndTitle, body);
    }

    public static string OfferArgs(Guid offerId) => "{\"offerId\":\"" + offerId.ToString("D") + "\"}";

    public static string Instant(DateTime utc)
        => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // "4 days · 3 nights · 18 to 21 Dec", "1 day · 18 Dec", "3 days · 2 nights · 30 Dec to 1 Jan".
    public static string DatesLine(DateOnly from, DateOnly to)
    {
        var days = Math.Max(1, to.DayNumber - from.DayNumber + 1);
        var head = days == 1 ? "1 day" : $"{days} days · {days - 1} {(days - 1 == 1 ? "night" : "nights")}";
        string range;
        if (days == 1) range = $"{from.Day} {from.ToString("MMM", En)}";
        else if (from.Year == to.Year && from.Month == to.Month) range = $"{from.Day} to {to.Day} {to.ToString("MMM", En)}";
        else range = $"{from.Day} {from.ToString("MMM", En)} to {to.Day} {to.ToString("MMM", En)}";
        return $"{head} · {range}";
    }

    // Event ring line1: "Sun 7 Dec, 6:00 PM" (IST).
    public static string EventLine(DateTime atUtc)
    {
        var ist = DateTime.SpecifyKind(atUtc.ToUniversalTime(), DateTimeKind.Unspecified) + IstTime.Offset;
        return $"{ist.ToString("ddd", En)} {ist.Day} {ist.ToString("MMM", En)}, {ist.ToString("h:mm tt", CultureInfo.InvariantCulture)}";
    }

    // Event ring line2: "Kathgodam to Tallital Boat Club"; the event city when the traveller has no pickup hub.
    public static string EventRouteLine(string? from, string? place)
    {
        var a = string.IsNullOrWhiteSpace(from) ? null : from.Trim();
        var b = string.IsNullOrWhiteSpace(place) ? null : place.Trim();
        if (a is null) return b ?? string.Empty;
        // An event venue is a city: a pickup of the same name is written once.
        return b is null || string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ? a : $"{a} to {b}";
    }

    // "Kathgodam to Nainital, Ranikhet"; after three cities "+N" for the rest.
    public static string RouteLine(string? pickupName, IReadOnlyList<string> cities)
    {
        var shown = string.Join(", ", cities.Take(MaxCitiesShown));
        if (cities.Count > MaxCitiesShown) shown += $" +{cities.Count - MaxCitiesShown}";
        var pickup = string.IsNullOrWhiteSpace(pickupName) ? null : pickupName.Trim();
        if (pickup is null) return shown;
        return shown.Length == 0 ? pickup : $"{pickup} to {shown}";
    }

    // "4 seater · 2 travellers"; seats never fall below the travellers (O2).
    public static string SeatsLine(int seats, int travellers)
        => $"{seats.ToString(CultureInfo.InvariantCulture)} seater · {travellers} {(travellers == 1 ? "traveller" : "travellers")}";
}
