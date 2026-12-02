namespace RentNearBy.Core.Models.TaxiRequests;

// Dates a request occupies (P5): first needed day to last needed day, both included.
public readonly record struct TaxiDateRange(DateOnly From, DateOnly To)
{
    public int Days => To.DayNumber - From.DayNumber + 1;

    public bool IsValid => From <= To;

    // Inclusive on both ends: back to back ranges (to = next from) overlap, a gap of a day does not.
    public bool Overlaps(TaxiDateRange other) => Overlaps(From, To, other.From, other.To);

    public static bool Overlaps(DateOnly aFrom, DateOnly aTo, DateOnly bFrom, DateOnly bTo) => aFrom <= bTo && bFrom <= aTo;

    // Pickup = the arrival day, drop = the leaving day, sightseeing = its first and last chosen date. Null when no section
    // is on (the create rules refuse that before).
    public static TaxiDateRange? Occupied(bool pickup, bool drop, DateOnly start, DateOnly end, IReadOnlyCollection<DateOnly> dates)
    {
        DateOnly? first = null, last = null;
        void Take(DateOnly d)
        {
            first = first is { } f && f <= d ? f : d;
            last = last is { } l && l >= d ? l : d;
        }
        if (pickup) Take(start);
        if (drop) Take(end);
        foreach (var d in dates) Take(d);
        return first is { } a && last is { } b ? new TaxiDateRange(a, b) : null;
    }

    // An event taxi occupies the IST day of the event only.
    public static TaxiDateRange Single(DateOnly day) => new(day, day);
}
