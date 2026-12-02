using System.Text.Json;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.TaxiRequests;

public sealed record TaxiSnapshotPickup(string Name, DateOnly Date, TimeOnly? Time = null);

public sealed record TaxiSnapshotDrop(string Name, bool SameAsPickup, DateOnly Date, TimeOnly? Time = null, bool EventPlace = false);

public sealed record TaxiSnapshotDay(DateOnly Date, bool Taxi, IReadOnlyList<string> Places);

// The facts a snapshot is built from: the stored outing row, the server's pickup lists and the plan places read by the
// server (null = the traveller did not share them, or an event). Nothing here comes from the request body except the
// sections, the chosen dates and the pickup / drop keys already checked against the lists.
public sealed record TaxiSnapshotInput(
    string Name,
    string Kind,
    string City,
    DateOnly Start,
    DateOnly End,
    int Adults,
    int Children,
    DateTime? EventAt,
    string? EventPlace,
    bool Pickup,
    string? PickupName,
    bool Drop,
    bool DropSameAsPickup,
    string? DropName,
    IReadOnlyCollection<DateOnly> SightseeingDates,
    OutingPlaces? Places);

// The outing as the driver sees it, frozen when the request is created (TaxiRequests.TripSnapshotJson). No km, minutes or
// route: the driver sees the dates, the city and, when the traveller shared them, the place names.
public sealed record TaxiTripSnapshot(
    string Name,
    string Kind,
    string City,
    int Adults,
    int Children,
    DateTime? EventAt,
    TaxiSnapshotPickup? Pickup,
    TaxiSnapshotDrop? Drop,
    IReadOnlyList<TaxiSnapshotDay> Days,
    IReadOnlyList<string> Places)
{
    public const int MaxPlaces = 20;
    public const int MaxPlaceLength = 60;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public bool IsEvent => Kind == OutingKinds.WireEvent;

    public static TaxiTripSnapshot Build(TaxiSnapshotInput input)
    {
        var isEvent = input.Kind == OutingKinds.Event;
        var names = CleanPlaces(isEvent ? null : input.Places);
        var dated = !isEvent && input.Places is { HasDays: true };

        var days = new List<TaxiSnapshotDay>();
        if (!isEvent)
        {
            var chosen = input.SightseeingDates.ToHashSet();
            for (var d = input.Start; d <= input.End; d = d.AddDays(1))
            {
                var dayNumber = d.DayNumber - input.Start.DayNumber + 1;
                var taxi = chosen.Contains(d) || (input.Pickup && d == input.Start) || (input.Drop && d == input.End);
                var places = dated ? names.Where(p => p.Day == dayNumber).Select(p => p.Name).ToList() : [];
                days.Add(new TaxiSnapshotDay(d, taxi, places));
            }
        }
        var flat = names.Where(p => !dated || p.Day is null).Select(p => p.Name).ToList();

        TaxiSnapshotPickup? pickup = input.Pickup && input.PickupName is { Length: > 0 } pickupName
            ? new TaxiSnapshotPickup(pickupName, input.Start)
            : null;

        TaxiSnapshotDrop? drop;
        if (isEvent)
        {
            var at = input.EventAt is { } e ? e.ToUniversalTime() : (DateTime?)null;
            drop = new TaxiSnapshotDrop(input.EventPlace ?? input.City, false, input.Start,
                at is { } t ? TimeOnly.FromTimeSpan(IstTime.TimeOfDayIst(t)) : null, EventPlace: true);
        }
        else
        {
            var dropText = input.DropSameAsPickup ? input.PickupName : input.DropName;
            drop = input.Drop && dropText is { Length: > 0 } ? new TaxiSnapshotDrop(dropText, input.DropSameAsPickup, input.End) : null;
        }

        return new TaxiTripSnapshot(input.Name, OutingKinds.ToWire(input.Kind), input.City, input.Adults, input.Children,
            isEvent ? input.EventAt?.ToUniversalTime() : null, pickup, drop, days, flat);
    }

    // Cleaned, cut to MaxPlaceLength, at most MaxPlaces in plan order; empty names are left out.
    private static List<(string Name, int? Day)> CleanPlaces(OutingPlaces? places)
    {
        if (places is null) return [];
        var result = new List<(string Name, int? Day)>();
        foreach (var p in places.All)
        {
            var name = TripTextSafety.Clean(p.Name, MaxPlaceLength);
            if (name.Length == 0) continue;
            result.Add((name, p.Day));
            if (result.Count == MaxPlaces) break;
        }
        return result;
    }

    // Shared place names in all (per day and flat), for the request DTO count and the calendar text.
    public int PlacesShared => Places.Count + Days.Sum(d => d.Places.Count);

    public TaxiRingSnapshot ToRing(TaxiDateRange occupied, bool pickup, bool sightseeing, bool drop, int seats, int travellers)
        => new(occupied.From, occupied.To, Pickup?.Name, [City], pickup, sightseeing, drop, seats, travellers, EventAt,
            IsEvent ? Drop?.Name : null);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static TaxiTripSnapshot? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<TaxiTripSnapshot>(json, JsonOptions);
            return s is null ? null : s with { Days = s.Days ?? [], Places = s.Places ?? [], City = s.City ?? string.Empty, Name = s.Name ?? string.Empty };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
