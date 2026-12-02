namespace RentNearBy.Core.Models;

public static class TripRowKinds
{
    public const string GettingThere = "gettingThere", Stay = "stay", Between = "between", Taxi = "taxi", ComingBack = "comingBack";
}

// done = own, confirmed, booked (the traveller's word); a saved plan is not done; in progress = asked, offer; skipped rows leave the total.
public static class TripRowStates
{
    public const string Todo = "todo", Asked = "asked", Offer = "offer", Confirmed = "confirmed", Own = "own",
        Saved = "saved", Booked = "booked", Skipped = "skipped", Attention = "attention";

    public static bool IsDone(string state) => state is Own or Confirmed or Booked;
    public static bool IsInProgress(string state) => state is Asked or Offer;
}

// Wire id: gettingThere | stay:2 | between:2 | taxi | comingBack.
public sealed record TripRowKey(string Kind, int? LegIndex)
{
    public string Id
    {
        get
        {
            var perCity = Kind == TripRowKinds.Stay || Kind == TripRowKinds.Between;
            return perCity && LegIndex is { } k ? $"{Kind}:{k}" : Kind;
        }
    }

    public static TripRowKey? Parse(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var parts = id.Split(':');
        var kind = parts[0];
        if (kind is TripRowKinds.GettingThere or TripRowKinds.Taxi or TripRowKinds.ComingBack)
            return parts.Length == 1 ? new TripRowKey(kind, null) : null;
        if (kind is TripRowKinds.Stay or TripRowKinds.Between)
            return parts.Length == 2 && int.TryParse(parts[1], out var k) && k >= 1 ? new TripRowKey(kind, k) : null;
        return null;
    }
}
