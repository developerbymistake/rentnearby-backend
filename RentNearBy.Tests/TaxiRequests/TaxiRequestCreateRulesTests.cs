using System.Text.Json;
using System.Text.Json.Nodes;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// Contract T2 rules that do not depend on the dates (sections, seats, pickup / drop lists, dispatch keys), P25 legacy block,
// O3 overlap error, T5 cancel, AD4 note. The date rules are TaxiCreateByDatesRulesTests; the event rules TaxiEventRequestTests.
public class TaxiRequestCreateRulesTests
{
    internal const long City = 632970, Kathgodam = 6377270, Haldwani = 2552100, Ramnagar = 2738820;
    internal static readonly DateOnly Today = new(2026, 12, 10);
    internal static readonly DateOnly Start = new(2026, 12, 18);
    internal static readonly DateOnly End = new(2026, 12, 21);

    internal static TaxiCreateFacts Facts(DateOnly? start = null, DateOnly? end = null, bool rough = false, bool completed = false,
        DateOnly? today = null, long[]? pickup = null, long[]? drop = null, int cityDrivers = 15, int travellers = 2, int? windowMonths = null)
        => new(OutingKinds.Plan, rough ? null : start ?? Start, rough ? null : end ?? End, rough, windowMonths, completed, today ?? Today,
            IstTime.IstMidnightUtc(today ?? Today).AddHours(10), City, pickup ?? [Kathgodam, Haldwani], drop ?? [Ramnagar, Kathgodam],
            cityDrivers, travellers, null);

    internal static CreateTaxiRequestDto Body(bool pickup = true, long? pickupKey = Kathgodam, bool sightseeing = true, DateOnly[]? dates = null,
        bool drop = true, bool same = true, long? dropKey = null, int seats = 4, bool share = false)
        => new()
        {
            ClientRequestId = Guid.NewGuid(),
            Pickup = new CreateTaxiPickupDto { On = pickup, CityKey = pickupKey },
            Sightseeing = new CreateTaxiSightseeingDto { On = sightseeing, Dates = (dates ?? [Start, Start.AddDays(1), End]).ToList() },
            Drop = new CreateTaxiDropDto { On = drop, SameAsPickup = same, CityKey = dropKey },
            Seats = seats,
            SharePlaces = share,
        };

    internal static void Refused(TaxiCreateCheck check, int status, string type)
    {
        Assert.Null(check.Plan);
        Assert.NotNull(check.Error);
        Assert.Equal(status, check.Error!.Status);
        Assert.Equal(type, check.Error.Type);
    }

    [Fact]
    public void Contract_sample_body_passes_every_rule()
    {
        var text = File.ReadAllText(Path.Combine(ContractSamplesGuardTests.SamplesDir, "taxi_request_create.json"));
        var body = JsonSerializer.Deserialize<CreateTaxiRequestDto>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var check = TaxiRequestCreateRules.Check(body, Facts());
        Assert.Null(check.Error);
        Assert.Equal(new TaxiDateRange(Start, End), check.Plan!.Occupied);
        Assert.Equal(Kathgodam, check.Plan.DropCityKey);
        Assert.True(check.Plan.DropSameAsPickup);
        Assert.Equal([Start, Start.AddDays(1), End], check.Plan.SightseeingDates);
        Assert.True(body.SharePlaces);
    }

    [Fact]
    public void An_unknown_member_in_the_body_is_refused()
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CreateTaxiRequestDto>(
            """{"seats":4,"dayStats":[{"day":1,"km":2,"minutes":3}]}""", new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    [Fact]
    public void All_sections_off_is_taxi_sections_required()
        => Refused(TaxiRequestCreateRules.Check(Body(pickup: false, sightseeing: false, drop: false), Facts()), 400, TaxiRequestErrorTypes.TaxiSectionsRequired);

    [Fact]
    public void Pickup_city_not_in_the_list_is_pickup_not_available()
        => Refused(TaxiRequestCreateRules.Check(Body(pickupKey: Ramnagar), Facts()), 409, TaxiRequestErrorTypes.PickupNotAvailable);

    [Fact]
    public void Pickup_without_a_city_is_pickup_not_available()
        => Refused(TaxiRequestCreateRules.Check(Body(pickupKey: null), Facts()), 409, TaxiRequestErrorTypes.PickupNotAvailable);

    [Fact]
    public void Drop_same_as_pickup_needs_pickup_on()
        => Refused(TaxiRequestCreateRules.Check(Body(pickup: false), Facts()), 409, TaxiRequestErrorTypes.DropNotAvailable);

    [Fact]
    public void Drop_city_not_in_the_list_is_drop_not_available()
        => Refused(TaxiRequestCreateRules.Check(Body(same: false, dropKey: Haldwani), Facts()), 409, TaxiRequestErrorTypes.DropNotAvailable);

    [Fact]
    public void Drop_city_from_the_drop_list_is_accepted()
    {
        var plan = TaxiRequestCreateRules.Check(Body(same: false, dropKey: Ramnagar), Facts()).Plan!;
        Assert.Equal(Ramnagar, plan.DropCityKey);
        Assert.False(plan.DropSameAsPickup);
    }

    [Fact]
    public void Sightseeing_only_without_any_driver_route_is_no_drivers_near_here()
        => Refused(TaxiRequestCreateRules.Check(Body(pickup: false, drop: false), Facts(cityDrivers: 0)), 409, TaxiRequestErrorTypes.NoDriversNearHere);

    [Fact]
    public void Completed_trip_is_refused()
        => Refused(TaxiRequestCreateRules.Check(Body(), Facts(completed: true)), 409, TripEnquiryErrorTypes.TripCompleted);

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    public void Seats_other_than_4_6_7_12_are_refused(int seats)
        => Refused(TaxiRequestCreateRules.Check(Body(seats: seats), Facts()), 400, TaxiRequestCreateRules.BadRequestType);

    [Theory]
    [InlineData(4, 4)]
    [InlineData(6, 5)]
    [InlineData(12, 12)]
    public void Seats_that_hold_every_traveller_pass(int seats, int travellers)
        => Assert.Null(TaxiRequestCreateRules.Check(Body(seats: seats), Facts(travellers: travellers)).Error);

    [Theory]
    [InlineData(4, 5)]
    [InlineData(7, 8)]
    public void Seats_fewer_than_the_travellers_are_seats_too_few(int seats, int travellers)
        => Refused(TaxiRequestCreateRules.Check(Body(seats: seats), Facts(travellers: travellers)), 400, TaxiRequestErrorTypes.SeatsTooFew);

    [Fact]
    public void More_than_12_travellers_are_too_many_travellers()
        => Refused(TaxiRequestCreateRules.Check(Body(seats: 12), Facts(travellers: 13)), 400, TaxiRequestErrorTypes.TooManyTravellers);

    [Fact]
    public void Dispatch_keys_for_pickup_drop_only_and_sightseeing_only()
    {
        var pickup = TaxiRequestCreateRules.Check(Body(), Facts()).Plan!;
        Assert.Equal((Kathgodam, City, (long?)Kathgodam), (pickup.DispatchCityKey, pickup.MatchToCityKey, pickup.MatchFromCityKey));

        var dropOnly = TaxiRequestCreateRules.Check(Body(pickup: false, sightseeing: false, same: false, dropKey: Ramnagar), Facts()).Plan!;
        Assert.Equal((Ramnagar, City, (long?)Ramnagar), (dropOnly.DispatchCityKey, dropOnly.MatchToCityKey, dropOnly.MatchFromCityKey));

        var sightseeingOnly = TaxiRequestCreateRules.Check(Body(pickup: false, drop: false), Facts()).Plan!;
        Assert.Equal((City, City, (long?)null), (sightseeingOnly.DispatchCityKey, sightseeingOnly.MatchToCityKey, sightseeingOnly.MatchFromCityKey));
    }

    [Theory]
    [InlineData(null, null, 1, 1)]
    [InlineData(null, null, 4, 4)]
    [InlineData(null, null, 30, 12)]
    [InlineData((short)2, null, 9, 2)]
    [InlineData((short)2, (short)1, 9, 3)]
    public void Travellers_are_the_stored_party_else_the_going_count(short? adults, short? children, int going, int expected)
        => Assert.Equal(expected, TaxiRequestCreateRules.TravellersOf(adults, children, going));

    // O3 + O10
    [Fact]
    public void Overlap_error_names_the_other_trip()
    {
        var tripId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var error = TaxiRequestCreateRules.OverlapError(new TaxiOverlap(tripId, " Hills trip ", requestId, Start, Start.AddDays(2)));
        Assert.Equal((409, TaxiRequestErrorTypes.OverlappingTaxiRequest), (error.Status, error.Type));
        Assert.Equal("You already have a taxi request for these dates in Hills trip", error.Message);
        var data = Assert.IsType<OverlappingTaxiRequestData>(error.Data);
        Assert.Equal((tripId, "Hills trip", requestId, Start, Start.AddDays(2)), (data.TripId, data.TripName, data.RequestId, data.DateFrom, data.DateTo));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Overlap_error_without_a_trip_name_says_another_trip(string name)
    {
        var error = TaxiRequestCreateRules.OverlapError(new TaxiOverlap(Guid.NewGuid(), name, Guid.NewGuid(), Start, Start));
        Assert.Equal("You already have a taxi request for these dates in another trip", error.Message);
        Assert.Equal("another trip", ((OverlappingTaxiRequestData)error.Data!).TripName);
    }

    private static TripEnquiry Row(string status, bool journeyCar = false, string kind = TripEnquiryKinds.Taxi) => new()
    {
        Id = Guid.NewGuid(),
        TripId = Guid.NewGuid(),
        Kind = kind,
        Status = status,
        Day = journeyCar ? (short)1 : null,
        ContextJson = journeyCar ? "{\"journeyId\":\"" + Guid.NewGuid() + "\",\"legIndex\":1}" : "{}",
    };

    [Fact]
    public void Legacy_local_taxi_ask_blocks_create_and_lists_the_rows()
    {
        var asked = Row(TripEnquiryStatuses.Asked);
        var fare = Row(TripEnquiryStatuses.FareSent);
        var confirmed = Row(TripEnquiryStatuses.ConfirmedByBoth);
        var booked = Row(TripEnquiryStatuses.BookedByTraveller);
        var closed = Row(TripEnquiryStatuses.CancelledByTraveller);
        var stay = Row(TripEnquiryStatuses.Asked, kind: TripEnquiryKinds.Stay);

        var block = TaxiRequestCreateRules.LegacyBlock([asked, fare, confirmed, booked, closed, stay]);

        Assert.NotNull(block);
        Assert.Equal([asked.Id, fare.Id, confirmed.Id, booked.Id], block!.Enquiries.Select(e => e.Id));
        Assert.Equal([false, false, true, true], block.Enquiries.Select(e => e.Booked));
        Assert.Null(TaxiRequestCreateRules.LegacyBlock([closed, stay]));
    }

    [Fact]
    public void Journey_car_rows_do_not_block_create()
    {
        var car = Row(TripEnquiryStatuses.ConfirmedByBoth, journeyCar: true);
        var carAsk = Row(TripEnquiryStatuses.Asked, journeyCar: true);
        Assert.True(TripSegmentRows.IsSegment(car));
        Assert.Null(TaxiRequestCreateRules.LegacyBlock([car, carAsk]));
    }

    [Fact]
    public void Legacy_error_equals_the_contract_sample()
    {
        var row = Row(TripEnquiryStatuses.Asked);
        row.Id = Guid.Parse("c7d1e2f3-4a5b-4c6d-8e9f-0a1b2c3d4e5f");
        var error = TaxiRequestCreateRules.LegacyError(TaxiRequestCreateRules.LegacyBlock([row])!);
        var envelope = new ApiResponse<LegacyTaxiActiveData>
        {
            Data = (LegacyTaxiActiveData)error.Data!,
            Status = error.Status.ToString(),
            Code = error.Status,
            Timestamp = 1797500000,
            Error = new ApiError { Message = error.Message, Type = error.Type },
        };

        var written = JsonNode.Parse(JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var sample = JsonNode.Parse(File.ReadAllText(Path.Combine(ContractSamplesGuardTests.SamplesDir, "error_legacy_taxi_active.json")));
        Assert.True(JsonNode.DeepEquals(sample, written), written!.ToJsonString());
    }

    [Theory]
    [InlineData(RequestStates.Open)]
    [InlineData(RequestStates.Collecting)]
    [InlineData(RequestStates.Selected)]
    public void Cancel_before_booking_needs_no_chip(string state)
    {
        var check = TaxiRequestCreateRules.CancelCheck(state, RequestEndReasons.PickupChanged, null);
        Assert.Equal(RequestEndReasons.PickupChanged, check.Plan!.EndReason);
        Assert.Null(check.Plan.Chip);
    }

    [Fact]
    public void Booked_cancel_needs_a_chip_and_ends_as_booking_cancelled_by_traveller()
    {
        Assert.Equal(TaxiRequestErrorTypes.ReasonRequired, TaxiRequestCreateRules.CancelCheck(RequestStates.Booked, RequestEndReasons.TravellerCancelled, null).Error!.Type);
        var check = TaxiRequestCreateRules.CancelCheck(RequestStates.Booked, RequestEndReasons.TravellerCancelled, ReasonChips.ChangedPlan);
        Assert.Equal(RequestEndReasons.BookingCancelledByTraveller, check.Plan!.EndReason);
        Assert.Equal(ReasonChips.ChangedPlan, check.Plan.Chip);
        Assert.Equal(BookingCancelledBy.Traveller, check.Plan.CancelledBy);
    }

    [Theory]
    [InlineData(RequestStates.InProgress)]
    [InlineData(RequestStates.Completed)]
    [InlineData(RequestStates.Expired)]
    public void Cancel_in_progress_or_ended_is_state_invalid(string state)
        => Assert.Equal(TaxiRequestErrorTypes.TaxiRequestStateInvalid, TaxiRequestCreateRules.CancelCheck(state, RequestEndReasons.TravellerCancelled, null).Error!.Type);

    [Fact]
    public void Cancel_of_a_cancelled_request_is_a_repeat()
        => Assert.True(TaxiRequestCreateRules.CancelCheck(RequestStates.Cancelled, RequestEndReasons.TravellerCancelled, null).AlreadyDone);

    [Theory]
    [InlineData("AdminCancelled", null)]
    [InlineData(null, null)]
    [InlineData("TravellerCancelled", "Rude")]
    public void Cancel_reason_and_chip_must_be_contract_values(string? reason, string? chip)
        => Assert.Equal(400, TaxiRequestCreateRules.CancelCheck(RequestStates.Open, reason, chip).Error!.Status);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Admin_note_must_not_be_blank(string? note)
    {
        var (text, error) = TaxiRequestCreateRules.AdminNoteCheck(note);
        Assert.Null(text);
        Assert.Equal((400, TaxiRequestCreateRules.BadRequestType), (error!.Status, error.Type));
    }

    [Fact]
    public void Admin_note_over_300_characters_is_refused()
        => Assert.Equal(400, TaxiRequestCreateRules.AdminNoteCheck(new string('a', 301)).Error!.Status);

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    public void Admin_note_of_1_to_300_characters_is_kept_trimmed(int length)
    {
        var body = new string('a', length);
        var (text, error) = TaxiRequestCreateRules.AdminNoteCheck("  " + body + "  ");
        Assert.Null(error);
        Assert.Equal(body, text);
    }
}
