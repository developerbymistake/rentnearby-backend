using System.Text.Json;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// 07 D3, D4, 3.4: the driver snapshot of a plan is keyed by calendar dates, has one city, the party, and no km, minutes
// or route. Frozen at create (D6).
public class TaxiTripSnapshotTests
{
    private static readonly DateOnly Start = new(2026, 12, 6);
    private static readonly DateOnly End = new(2026, 12, 8);

    internal static TaxiSnapshotInput Input(OutingPlaces? places = null, DateOnly[]? dates = null, bool pickup = true, bool drop = true,
        bool same = true, string? dropName = null)
        => new("Nainital with friends", OutingKinds.Plan, "Nainital", Start, End, 2, 1, null, null, pickup, "Kathgodam railway station",
            drop, same, dropName, dates ?? [Start, Start.AddDays(1)], places);

    [Fact]
    public void Every_date_of_the_plan_is_a_day_and_taxi_marks_pickup_sightseeing_and_drop()
    {
        var s = TaxiTripSnapshot.Build(Input(dates: [Start.AddDays(1)], drop: false));
        Assert.Equal([Start, Start.AddDays(1), End], s.Days.Select(d => d.Date));
        Assert.Equal([true, true, false], s.Days.Select(d => d.Taxi));
        Assert.Equal(("plan", "Nainital", 2, 1), (s.Kind, s.City, s.Adults, s.Children));
        Assert.Null(s.Drop);
        Assert.Equal(("Kathgodam railway station", Start, (TimeOnly?)null), (s.Pickup!.Name, s.Pickup.Date, s.Pickup.Time));
    }

    [Fact]
    public void Drop_same_as_pickup_is_on_the_leaving_day()
    {
        var s = TaxiTripSnapshot.Build(Input());
        Assert.Equal(("Kathgodam railway station", true, End, false), (s.Drop!.Name, s.Drop.SameAsPickup, s.Drop.Date, s.Drop.EventPlace));
        Assert.True(s.Days[^1].Taxi);
    }

    [Fact]
    public void Drop_at_another_hub_uses_its_name()
    {
        var s = TaxiTripSnapshot.Build(Input(same: false, dropName: "Haldwani"));
        Assert.Equal(("Haldwani", false), (s.Drop!.Name, s.Drop.SameAsPickup));
    }

    [Fact]
    public void Json_has_no_km_minutes_or_cities()
    {
        var json = TaxiTripSnapshot.Build(Input()).ToJson();
        Assert.DoesNotContain("\"km\"", json);
        Assert.DoesNotContain("\"minutes\"", json);
        Assert.DoesNotContain("\"cities\"", json);
        Assert.Contains("\"city\":\"Nainital\"", json);
    }

    [Fact]
    public void Json_round_trips_and_bad_json_is_null()
    {
        var s = TaxiTripSnapshot.Build(Input());
        var back = TaxiTripSnapshot.FromJson(s.ToJson())!;
        Assert.Equal(s.ToJson(), back.ToJson());
        Assert.Null(TaxiTripSnapshot.FromJson("not json"));
        Assert.Null(TaxiTripSnapshot.FromJson(null));
        Assert.Empty(TaxiTripSnapshot.FromJson("{}")!.Days);
    }

    [Fact]
    public void Ring_route_line_is_pickup_to_the_city()
    {
        var ring = TaxiTripSnapshot.Build(Input()).ToRing(new TaxiDateRange(Start, End), true, true, true, 4, 3);
        Assert.Equal("Kathgodam railway station to Nainital", TaxiRingPayload.RouteLine(ring.PickupName, ring.Cities));
        Assert.Null(ring.EventAt);
    }

    [Fact]
    public void Snapshot_is_frozen_text_not_a_live_read()
    {
        var places = new OutingPlaces([new OutingPlace("a", "Naini Lake", "lake", 29.39, 79.45, null, null)], false);
        var json = TaxiTripSnapshot.Build(Input(places)).ToJson();
        Assert.Equal(["Naini Lake"], JsonSerializer.Deserialize<TaxiTripSnapshot>(json, TaxiTripSnapshot.JsonOptions)!.Places);
    }
}
