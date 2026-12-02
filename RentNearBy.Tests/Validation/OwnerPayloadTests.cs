using System.Text.Json;
using FluentValidation.Results;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Validation;

// The exact payload shapes of the owner's phone test (2026-11-07), run through the real validators and pure rules.
public class OwnerPayloadTests
{
    private static readonly SaveJourneyRequestValidator SaveJourney = new();
    private static readonly AskDriversRequestValidator AskDrivers = new();

    private static DateOnly Soon => JourneyRules.TodayIst(DateTime.UtcNow).AddDays(10);

    private static readonly string Kamalwaganja = TaxiWaysKeys.VirtualKey(29.2189, 79.5130, false);
    private static readonly string Kathgodam = TaxiWaysKeys.PlaceKeyAtlas(210000123);
    private static readonly string Nainital = TaxiWaysKeys.PlaceKeyAtlas(210000456);
    private static readonly string Almora = TaxiWaysKeys.PlaceKeyAtlas(210000789);

    private static SaveJourneyLegRequest Leg(int index, string from, string to, string fromName = "", string toName = "") => new()
    {
        LegIndex = index, LegKey = TaxiWaysKeys.LegKey(from, to), FromName = fromName, ToName = toName,
        FromLat = 29.2, FromLng = 79.5, ToLat = 29.4, ToLng = 79.4,
        DriverTaxiId = Guid.NewGuid(), ListedFare = 0, CoverTaxiIds = new(),
    };

    private static SaveJourneyRequest Kamal(Guid? tripId = null, int? legIndex = null) => new()
    {
        FromName = "", FromLat = 29.2189, FromLng = 79.5130, ToName = "Nainital", ToLat = 29.38, ToLng = 79.46,
        Date = Soon, People = 4,
        PlanKey = TaxiWaysKeys.PlanKey([Kamalwaganja, Kathgodam, Nainital]),
        Legs = [Leg(1, Kamalwaganja, Kathgodam, "", "Kathgodam Railway Station"), Leg(2, Kathgodam, Nainital, "Kathgodam Railway Station", "Nainital")],
        TripId = tripId, LegIndex = legIndex,
    };

    private static SaveJourneyRequest Single(Guid? b1, Guid? b2) => new()
    {
        FromName = "Nainital", FromLat = 29.38, FromLng = 79.46, ToName = "Almora", ToLat = 29.59, ToLng = 79.65,
        Date = Soon, People = 3,
        PlanKey = TaxiWaysKeys.PlanKey([Nainital, Almora]),
        Legs = [new SaveJourneyLegRequest
        {
            LegIndex = 1, LegKey = TaxiWaysKeys.LegKey(Nainital, Almora), FromName = "Nainital", ToName = "Almora",
            FromLat = 29.38, FromLng = 79.46, ToLat = 29.59, ToLng = 79.65,
            DriverTaxiId = Guid.NewGuid(), ListedFare = 3200, Backup1TaxiId = b1, Backup2TaxiId = b2,
        }],
    };




    [Fact]
    public void Kamalwaganja_VirtualKey_IsAValidPlanAndLegKey()
    {
        Assert.StartsWith("v:", Kamalwaganja);
        Assert.True(TaxiWaysKeys.IsValidKey(Kamal().PlanKey));
        Assert.True(TaxiWaysKeys.TryParsePlanKey(Kamal().PlanKey, out var keys));
        Assert.Equal(new[] { Kamalwaganja, Kathgodam, Nainital }, keys);
        Assert.True(TaxiWaysKeys.IsValidKey(Kamal().Legs[0].LegKey));
    }









    // ---- AskDriversRequest ----

    private static AskDriversRequest Ask(string fromName = "", string toName = "", params Guid[][] taxisPerLeg) => new()
    {
        Date = Soon, People = 4, JourneyId = Guid.NewGuid(), FromName = fromName, ToName = toName,
        Legs = taxisPerLeg.Select((ids, i) => new AskLegRequest
        {
            LegIndex = i + 1, LegKey = TaxiWaysKeys.LegKey(Kamalwaganja, Kathgodam), FromName = "", ToName = "",
            TaxiIds = ids.ToList(), CarOf = 1,
        }).ToList(),
    };







    // ---- SaveTripRequest: own everything, blank ----

    private const string Spot = "{\"id\":\"osm:N1\",\"name\":\"Mall Road\",\"latitude\":29.39,\"longitude\":79.45,\"category\":\"attraction\",\"visitMinutes\":60}";

    private const string OneCity = "[{\"index\":1,\"cityKey\":502141,\"cityName\":\"Nainital\",\"latitude\":29.38,\"longitude\":79.46}]";







    // ---- TaxiWaysSearchEngine anchors and name overlay (pure) ----

    private static TaxiWaysNetworkSnapshot Snapshot() => TaxiWaysFixture.Build(
        TaxiWaysFixture.Row("Haridwar", TaxiWaysFixture.Haridwar, "Rishikesh", TaxiWaysFixture.Rishikesh, 900));

    [Fact]
    public void AnchorFromKey_VirtualStart_NeverBlankName()
    {
        var key = TaxiWaysKeys.VirtualKey(29.2189, 79.5130, false);
        var anchor = TaxiWaysSearchEngine.AnchorFromKey(Snapshot(), key, TaxiWaysFixture.Options);

        Assert.NotNull(anchor);
        Assert.Equal(key, anchor!.Key);
        Assert.Equal("Pickup point", anchor.Name);
        Assert.False(anchor.MyLocation);
        Assert.Equal(29.219, anchor.Lat, 3);
    }

    [Fact]
    public void AnchorFromKey_VirtualEnd_IsDropPoint()
    {
        var key = TaxiWaysKeys.VirtualKey(29.38, 79.46, false);
        var anchor = TaxiWaysSearchEngine.AnchorFromKey(Snapshot(), key, TaxiWaysFixture.Options, true);

        Assert.Equal("Drop point", anchor!.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnchorFromKey_MyLocation_IsMyLocationAtEitherEnd(bool isEnd)
    {
        var key = TaxiWaysKeys.VirtualKey(29.2189, 79.5130, true);
        var anchor = TaxiWaysSearchEngine.AnchorFromKey(Snapshot(), key, TaxiWaysFixture.Options, isEnd);

        Assert.Equal("My location", anchor!.Name);
        Assert.True(anchor.MyLocation);
    }

    [Theory]
    [InlineData("a999999999")]
    [InlineData("v:abc:def")]
    [InlineData("v:95:10")]
    [InlineData("v:1")]
    [InlineData("zzz")]
    [InlineData("")]
    public void AnchorFromKey_UnknownOrMalformedKey_NullNoThrow(string key)
    {
        TaxiWaysAnchor? anchor = null;
        Assert.Null(Record.Exception(() => anchor = TaxiWaysSearchEngine.AnchorFromKey(Snapshot(), key, TaxiWaysFixture.Options)));
        Assert.Null(anchor);
    }

    private static WayPlanDto Plan(string startKey, string endKey) => new()
    {
        PlanKey = TaxiWaysKeys.PlanKey([startKey, Kathgodam, endKey]), Cars = 2, Total = 4000,
        Legs =
        [
            new WayLegDto { LegKey = TaxiWaysKeys.LegKey(startKey, Kathgodam), Index = 1, From = new WayPlaceDto { Key = startKey, Name = "Pickup point" }, To = new WayPlaceDto { Key = Kathgodam, Name = "Kathgodam Railway Station" } },
            new WayLegDto { LegKey = TaxiWaysKeys.LegKey(Kathgodam, endKey), Index = 2, From = new WayPlaceDto { Key = Kathgodam, Name = "Kathgodam Railway Station" }, To = new WayPlaceDto { Key = endKey, Name = "Drop point" } },
        ],
    };

    [Fact]
    public void NameOverlay_TypedNames_ApplyToVirtualEndsOnly_AndNeverTouchTheCachedCopy()
    {
        var cached = new List<WayPlanDto> { Plan(Kamalwaganja, TaxiWaysKeys.VirtualKey(29.38, 79.46, false)) };
        var endKey = cached[0].Legs[1].To.Key;

        var shown = TaxiWaysNameOverlay.Apply(cached, Kamalwaganja, "Kamalwaganja", endKey, "Nainital Mall Road");

        Assert.Equal("Kamalwaganja", shown[0].Legs[0].From.Name);
        Assert.Equal("Nainital Mall Road", shown[0].Legs[1].To.Name);
        Assert.Equal("Kathgodam Railway Station", shown[0].Legs[0].To.Name);
        Assert.Equal("Pickup point", cached[0].Legs[0].From.Name);
        Assert.Equal("Drop point", cached[0].Legs[1].To.Name);
    }

    [Fact]
    public void NameOverlay_NoNames_ReturnsSameList_AndRealPlaceKeepsItsName()
    {
        var cached = new List<WayPlanDto> { Plan(Nainital, Almora) };

        Assert.Same(cached, TaxiWaysNameOverlay.Apply(cached, Nainital, null, Almora, null));

        var shown = TaxiWaysNameOverlay.Apply(cached, Nainital, "Typed", Almora, "Typed too");
        Assert.Equal("Pickup point", shown[0].Legs[0].From.Name);
        Assert.Equal("Drop point", shown[0].Legs[1].To.Name);
    }

    [Fact]
    public void NameOverlay_EmptyPlansAndLegless_NoThrow()
    {
        Assert.Empty(TaxiWaysNameOverlay.Apply(new List<WayPlanDto>(), Kamalwaganja, "a", Nainital, "b"));
        var legless = new WayPlanDto();
        Assert.Null(Record.Exception(() => TaxiWaysNameOverlay.ApplyTo(legless, Kamalwaganja, "a", Nainital, "b")));
    }

    [Fact]
    public void Labels_TypedNameIsCutToMax_BlankFallsBackByKey()
    {
        Assert.Equal(JourneyRules.NameMax, TaxiWaysLabels.Of(new string('q', 300), Kamalwaganja, true, false).Length);
        Assert.Equal("Pickup point", TaxiWaysLabels.Of("", Kamalwaganja, true, false));
        Assert.Equal("Drop point", TaxiWaysLabels.Of(null, TaxiWaysKeys.VirtualKey(1, 2, false), false, true));
        Assert.Equal("My location", TaxiWaysLabels.Of("  ", TaxiWaysKeys.VirtualKey(1, 2, true), true, false));
        Assert.Equal("Stop", TaxiWaysLabels.Of(null, Kathgodam, false, false));
    }
}
