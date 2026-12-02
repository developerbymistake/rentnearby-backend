using System.Text.Json;
using FluentValidation;
using FluentValidation.TestHelper;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;

namespace RentNearBy.Tests.Validation;

public class TripExecutionValidatorsTests
{
    private static T Req<T>(Dictionary<string, object?> body, params (string Key, object? Value)[] overrides)
    {
        var copy = new Dictionary<string, object?>(body);
        foreach (var (k, v) in overrides) copy[k] = v;
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(copy, TripJson.Options), TripJson.Options)!;
    }

    private static TestValidationResult<T> Run<T>(IValidator<T> validator, T request) => validator.TestValidate(request);

    private static void Fails<T>(IValidator<T> validator, T request, string property)
    {
        var result = Run(validator, request);
        Assert.Contains(result.Errors, e => e.PropertyName == property || e.PropertyName.StartsWith(property + "[") || e.PropertyName.StartsWith(property + "."));
    }

    private static void Passes<T>(IValidator<T> validator, T request)
    {
        var result = Run(validator, request);
        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => $"{e.PropertyName}: {e.ErrorMessage}")));
    }

    // CreateTripEnquiryRequest
    private static readonly CreateTripEnquiryRequestValidator Create = new();

    private static Dictionary<string, object?> CreateBody() => new()
    {
        ["kind"] = "Stay", ["listingIds"] = new[] { Guid.NewGuid() }, ["checkIn"] = "2026-12-06", ["checkOut"] = "2026-12-08", ["stepKey"] = "stay",
    };

    [Fact]
    public void Create_valid_passes() => Passes(Create, Req<CreateTripEnquiryRequest>(CreateBody()));

    [Fact]
    public void Create_stay_kind_passes() => Passes(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("kind", "Stay")));

    [Theory]
    [InlineData("")]
    [InlineData("Room")]
    [InlineData("Taxi")]
    public void Create_kind_other_than_stay_fails(string kind) => Fails(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("kind", kind)), "Kind");

    [Theory]
    [InlineData("checkIn")]
    [InlineData("checkOut")]
    public void Create_without_a_date_fails(string field)
        => Fails(Create, Req<CreateTripEnquiryRequest>(CreateBody(), (field, null)), char.ToUpperInvariant(field[0]) + field[1..]);

    [Theory]
    [InlineData("2026-12-08", "2026-12-08")]
    [InlineData("2026-12-08", "2026-12-06")]
    [InlineData("2026-12-06", "2026-12-12")]
    public void Create_empty_reversed_or_over_five_nights_fails(string checkIn, string checkOut)
        => Assert.False(Run(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("checkIn", checkIn), ("checkOut", checkOut))).IsValid);

    [Fact]
    public void Create_five_nights_pass()
        => Passes(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("checkIn", "2026-12-06"), ("checkOut", "2026-12-11")));

    [Theory]
    [InlineData("stay:1")]
    [InlineData("taxi")]
    public void Create_step_other_than_stay_fails(string step) => Fails(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("stepKey", step)), "StepKey");

    [Fact]
    public void Create_day_keyed_members_are_refused_as_unknown()
        => Assert.Throws<JsonException>(() => Req<CreateTripEnquiryRequest>(CreateBody(), ("day", 1)));

    [Fact]
    public void Create_no_listings_fails() => Fails(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("listingIds", Array.Empty<Guid>())), "ListingIds");

    [Fact]
    public void Create_four_listings_fails() =>
        Fails(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("listingIds", Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray())), "ListingIds");

    [Fact]
    public void Create_three_listings_pass() =>
        Passes(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("listingIds", Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray())));

    [Fact]
    public void Create_duplicate_listings_are_removed_not_refused()
    {
        var id = Guid.NewGuid();
        Passes(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("listingIds", new[] { id, id })));
    }

    [Fact]
    public void Create_four_distinct_listings_fail() =>
        Fails(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("listingIds", Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray())), "ListingIds");

    [Fact]
    public void Create_empty_guid_fails() =>
        Fails(Create, Req<CreateTripEnquiryRequest>(CreateBody(), ("listingIds", new[] { Guid.Empty })), "ListingIds");

    // CancelTripEnquiryRequest
    private static readonly CancelTripEnquiryRequestValidator Cancel = new();

    [Fact]
    public void Cancel_null_reason_passes() => Passes(Cancel, Req<CancelTripEnquiryRequest>(new() { ["reason"] = null }));

    [Fact]
    public void Cancel_300_passes() => Passes(Cancel, Req<CancelTripEnquiryRequest>(new() { ["reason"] = new string('a', 300) }));

    [Fact]
    public void Cancel_301_fails() => Fails(Cancel, Req<CancelTripEnquiryRequest>(new() { ["reason"] = new string('a', 301) }), "Reason");

    // AcceptTripOfferRequest
    private static readonly AcceptTripOfferRequestValidator Accept = new();

    [Fact]
    public void Accept_defaults_pass() => Passes(Accept, Req<AcceptTripOfferRequest>(new()));

    [Fact]
    public void Accept_replace_id_passes() => Passes(Accept, Req<AcceptTripOfferRequest>(new() { ["replaceEnquiryId"] = Guid.NewGuid() }));

    [Fact]
    public void Accept_empty_replace_id_fails() =>
        Fails(Accept, Req<AcceptTripOfferRequest>(new() { ["replaceEnquiryId"] = Guid.Empty }), "ReplaceEnquiryId");

    [Fact]
    public void Accept_close_others_defaults_true() => Assert.True(Req<AcceptTripOfferRequest>(new()).CloseOthers);

    // SendTripOfferRequest
    private static readonly SendTripOfferRequestValidator Offer = new();

    private static object Line(string? room = "Deluxe", int units = 1, int guests = 4, int price = 1900) =>
        new { roomName = room, units, guests, pricePerNight = price };

    private static Dictionary<string, object?> OfferBody() => new()
    {
        ["checkIn"] = "2026-11-01", ["checkOut"] = "2026-11-02", ["lines"] = new[] { Line() },
        ["balanceNote"] = "at check-in", ["cancellationText"] = "Free till 24 h before", ["gstInvoice"] = false,
        ["inclusions"] = "Breakfast",
    };

    [Fact]
    public void Offer_valid_passes() => Passes(Offer, Req<SendTripOfferRequest>(OfferBody()));

    [Fact]
    public void Offer_check_out_not_after_check_in_fails()
    {
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("checkOut", "2026-11-01")), "CheckOut");
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("checkOut", "2026-10-30")), "CheckOut");
    }

    [Fact]
    // 07 D2: a plan is 5 nights at most, so an offer is too.
    public void Offer_5_nights_pass_6_fail()
    {
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("checkOut", "2026-11-06")));
        var result = Run(Offer, Req<SendTripOfferRequest>(OfferBody(), ("checkOut", "2026-11-07")));
        result.ShouldHaveValidationErrorFor("CheckOut").WithErrorMessage("Nights must be at most 5");
    }

    [Fact]
    public void Offer_no_lines_fail() => Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", Array.Empty<object>())), "Lines");

    [Fact]
    public void Offer_five_lines_pass_six_fail()
    {
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", Enumerable.Range(0, 5).Select(_ => Line()).ToArray())));
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", Enumerable.Range(0, 6).Select(_ => Line()).ToArray())), "Lines");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public void Offer_units_out_of_range_fail(int units) =>
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", new[] { Line(units: units) })), "Lines");

    [Theory]
    [InlineData(0)]
    [InlineData(41)]
    public void Offer_guests_out_of_range_fail(int guests) =>
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", new[] { Line(guests: guests) })), "Lines");

    [Theory]
    [InlineData(0)]
    [InlineData(9_900_001)]
    public void Offer_price_out_of_range_fail(int price) =>
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", new[] { Line(price: price) })), "Lines");

    // The per-night cap equals the stay listing cap.
    [Theory]
    [InlineData(200_001)]
    [InlineData(9_900_000)]
    public void Offer_price_edge_passes(int price) =>
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", new[] { Line(price: price) })));

    [Fact]
    public void Offer_room_name_41_fails() =>
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", new[] { Line(room: new string('a', 41)) })), "Lines");

    [Fact]
    public void Offer_room_name_null_passes() =>
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("lines", new[] { Line(room: null) })));

    [Fact]
    public void Offer_body_from_an_old_build_with_advance_amount_still_passes() =>
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("advanceAmount", 500)));

    [Fact]
    public void Offer_balance_note_121_fails() => Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("balanceNote", new string('a', 121))), "BalanceNote");

    [Fact]
    public void Offer_cancellation_301_fails() =>
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("cancellationText", new string('a', 301))), "CancellationText");

    [Fact]
    public void Offer_inclusions_201_fails() => Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("inclusions", new string('a', 201))), "Inclusions");

    [Fact]
    public void Offer_ignores_a_legacy_needs_field() =>
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("needsEchoed", new[] { "bogus" })));

    // TripOwnerListQuery
    private static readonly TripOwnerListQueryValidator OwnerList = new();

    private static Dictionary<string, object?> ListBody() => new() { ["status"] = "new", ["page"] = 1, ["pageSize"] = 20 };

    [Theory]
    [InlineData("new")]
    [InlineData("offered")]
    [InlineData("confirmed")]
    [InlineData("closed")]
    public void OwnerList_known_buckets_pass(string status) => Passes(OwnerList, Req<TripOwnerListQuery>(ListBody(), ("status", status)));

    [Fact]
    public void OwnerList_unknown_bucket_fails() => Fails(OwnerList, Req<TripOwnerListQuery>(ListBody(), ("status", "all")), "Status");

    [Fact]
    public void OwnerList_page_zero_fails() => Fails(OwnerList, Req<TripOwnerListQuery>(ListBody(), ("page", 0)), "Page");

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void OwnerList_page_size_out_of_range_fails(int size) => Fails(OwnerList, Req<TripOwnerListQuery>(ListBody(), ("pageSize", size)), "PageSize");

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void OwnerList_page_size_edges_pass(int size) => Passes(OwnerList, Req<TripOwnerListQuery>(ListBody(), ("pageSize", size)));

    // DriverFareRequest
    private static readonly DriverFareRequestValidator DriverFare = new();

    [Theory]
    [InlineData(99)]
    [InlineData(0)]
    [InlineData(9_900_001)]
    public void DriverFare_out_of_range_fails(int fare) =>
        Fails(DriverFare, Req<DriverFareRequest>(new() { ["fare"] = fare, ["note"] = null }), "Fare");

    [Theory]
    [InlineData(100)]
    [InlineData(3800)]
    [InlineData(9_900_000)]
    public void DriverFare_in_range_passes(int fare) =>
        Passes(DriverFare, Req<DriverFareRequest>(new() { ["fare"] = fare, ["note"] = "Hill route" }));

    [Fact]
    public void DriverFare_note_length()
    {
        Fails(DriverFare, Req<DriverFareRequest>(new() { ["fare"] = 3800, ["note"] = new string('a', 301) }), "Note");
        Passes(DriverFare, Req<DriverFareRequest>(new() { ["fare"] = 3800, ["note"] = new string('a', 300) }));
    }

    // TripDriverListQuery
    private static readonly TripDriverListQueryValidator DriverList = new();

    private static Dictionary<string, object?> DriverListBody() => new() { ["status"] = "new", ["page"] = 1, ["pageSize"] = 20 };

    [Theory]
    [InlineData("new")]
    [InlineData("replied")]
    [InlineData("booked")]
    [InlineData("closed")]
    public void DriverList_known_buckets_pass(string status) =>
        Passes(DriverList, Req<TripDriverListQuery>(DriverListBody(), ("status", status)));

    [Theory]
    [InlineData("offered")]
    [InlineData("confirmed")]
    [InlineData("all")]
    [InlineData("")]
    public void DriverList_stay_buckets_fail(string status) =>
        Fails(DriverList, Req<TripDriverListQuery>(DriverListBody(), ("status", status)), "Status");

    [Fact]
    public void DriverList_page_zero_fails() => Fails(DriverList, Req<TripDriverListQuery>(DriverListBody(), ("page", 0)), "Page");

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void DriverList_page_size_out_of_range_fails(int size) =>
        Fails(DriverList, Req<TripDriverListQuery>(DriverListBody(), ("pageSize", size)), "PageSize");

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void DriverList_page_size_edges_pass(int size) =>
        Passes(DriverList, Req<TripDriverListQuery>(DriverListBody(), ("pageSize", size)));

    // UpdateStayShareDetailsRequest
    private static readonly UpdateStayShareDetailsRequestValidator StayShare = new();

    [Fact]
    public void StayShare_nulls_keep_and_pass() =>
        Passes(StayShare, Req<UpdateStayShareDetailsRequest>(new() { ["upiId"] = null, ["whatsAppNumber"] = null }));

    [Fact]
    public void StayShare_empty_strings_clear_and_pass() =>
        Passes(StayShare, Req<UpdateStayShareDetailsRequest>(new() { ["upiId"] = "", ["whatsAppNumber"] = "" }));

    [Fact]
    public void StayShare_valid_values_pass() =>
        Passes(StayShare, Req<UpdateStayShareDetailsRequest>(new() { ["upiId"] = "name@bank", ["whatsAppNumber"] = "9876543210" }));

    [Theory]
    [InlineData("name")]
    [InlineData("@bank")]
    [InlineData("name@bank.com")]
    public void StayShare_bad_upi_fails(string upi) =>
        Fails(StayShare, Req<UpdateStayShareDetailsRequest>(new() { ["upiId"] = upi, ["whatsAppNumber"] = null }), "UpiId");

    [Theory]
    [InlineData("12345")]
    [InlineData("5876543210")]
    public void StayShare_bad_phone_fails(string phone) =>
        Fails(StayShare, Req<UpdateStayShareDetailsRequest>(new() { ["upiId"] = null, ["whatsAppNumber"] = phone }), "WhatsAppNumber");

    // AdminCloseTripEnquiryRequest
    private static readonly AdminCloseTripEnquiryRequestValidator AdminClose = new();

    [Fact]
    public void AdminClose_nine_chars_fails() =>
        Fails(AdminClose, Req<AdminCloseTripEnquiryRequest>(new() { ["note"] = new string('a', 9) }), "Note");

    [Fact]
    public void AdminClose_ten_chars_passes() =>
        Passes(AdminClose, Req<AdminCloseTripEnquiryRequest>(new() { ["note"] = new string('a', 10) }));

    [Fact]
    public void AdminClose_three_hundred_passes_and_301_fails()
    {
        Passes(AdminClose, Req<AdminCloseTripEnquiryRequest>(new() { ["note"] = new string('a', 300) }));
        Fails(AdminClose, Req<AdminCloseTripEnquiryRequest>(new() { ["note"] = new string('a', 301) }), "Note");
    }

    [Fact]
    public void AdminClose_missing_or_blank_note_fails()
    {
        Fails(AdminClose, Req<AdminCloseTripEnquiryRequest>(new() { ["note"] = null }), "Note");
        Fails(AdminClose, Req<AdminCloseTripEnquiryRequest>(new() { ["note"] = "          " }), "Note");
    }

    // Phase 2: counter, change request, revised offer, counterOfferId
    private static readonly CounterRequestValidator Counter = new();
    private static readonly ChangeRequestRequestValidator Change = new();
    private static readonly RevisedOfferRequestValidator Revised = new();

    [Theory]
    [InlineData(100)]
    [InlineData(3600)]
    [InlineData(200001)]
    [InlineData(9900000)]
    public void Counter_price_inside_range_passes(int price) =>
        Passes(Counter, Req<CounterRequest>(new() { ["pricePerNight"] = price }));

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    [InlineData(9900001)]
    [InlineData(-5)]
    public void Counter_price_outside_range_fails(int price)
    {
        var result = Run(Counter, Req<CounterRequest>(new() { ["pricePerNight"] = price }));
        Assert.Contains(result.Errors, e => e.PropertyName == "PricePerNight");
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Price per night must be between Rs 100 and Rs 99,00,000");
    }

    [Fact]
    public void Counter_note_limit_is_300()
    {
        Passes(Counter, Req<CounterRequest>(new() { ["pricePerNight"] = 3600, ["note"] = new string('a', 300) }));
        Passes(Counter, Req<CounterRequest>(new() { ["pricePerNight"] = 3600, ["note"] = null }));
        Fails(Counter, Req<CounterRequest>(new() { ["pricePerNight"] = 3600, ["note"] = new string('a', 301) }), "Note");
    }

    private static Dictionary<string, object?> ChangeBody() => new()
    {
        ["checkIn"] = "2026-11-08", ["checkOut"] = "2026-11-09", ["adults"] = 2, ["kids"] = 0, ["rooms"] = 1, ["note"] = "Two guests dropped out",
    };

    [Fact]
    public void Change_valid_passes() => Passes(Change, Req<ChangeRequestRequest>(ChangeBody()));

    // I-7 (owner 2026-11-28): adults + kids together at most 12, at least 1 adult.
    [Fact]
    public void Change_people_total_is_12()
    {
        Passes(Change, Req<ChangeRequestRequest>(ChangeBody(), ("adults", 12), ("kids", 0)));
        Passes(Change, Req<ChangeRequestRequest>(ChangeBody(), ("adults", 4), ("kids", 8)));
        Fails(Change, Req<ChangeRequestRequest>(ChangeBody(), ("adults", 12), ("kids", 1)), "Kids");
        Fails(Change, Req<ChangeRequestRequest>(ChangeBody(), ("adults", 0)), "Adults");
        Fails(Change, Req<ChangeRequestRequest>(ChangeBody(), ("kids", -1)), "Kids");
    }

    [Fact]
    public void Change_equal_or_reversed_dates_fail()
    {
        Fails(Change, Req<ChangeRequestRequest>(ChangeBody(), ("checkOut", "2026-11-08")), "CheckOut");
        Fails(Change, Req<ChangeRequestRequest>(ChangeBody(), ("checkOut", "2026-11-07")), "CheckOut");
    }

    [Fact]
    public void Change_nights_limit_is_5()
    {
        Passes(Change, Req<ChangeRequestRequest>(ChangeBody(), ("checkOut", "2026-11-13")));
        Run(Change, Req<ChangeRequestRequest>(ChangeBody(), ("checkOut", "2026-11-14")))
            .ShouldHaveValidationErrorFor("CheckOut").WithErrorMessage("Nights must be at most 5");
    }

    [Fact]
    public void Revised_five_nights_pass() =>
        Passes(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("checkOut", "2026-11-06")));

    [Theory]
    [InlineData("adults", 0, false)]
    [InlineData("adults", 1, true)]
    [InlineData("adults", 12, true)]
    [InlineData("kids", -1, false)]
    [InlineData("kids", 0, true)]
    [InlineData("kids", 10, true)]
    [InlineData("rooms", 0, false)]
    [InlineData("rooms", 1, true)]
    [InlineData("rooms", 15, true)]
    [InlineData("rooms", 16, false)]
    public void Change_people_and_rooms_limits(string field, int value, bool ok)
    {
        var req = Req<ChangeRequestRequest>(ChangeBody(), (field, value));
        if (ok) Passes(Change, req);
        else Fails(Change, req, char.ToUpperInvariant(field[0]) + field[1..]);
    }

    [Fact]
    public void Change_note_limit_is_300()
    {
        Passes(Change, Req<ChangeRequestRequest>(ChangeBody(), ("note", new string('a', 300))));
        Fails(Change, Req<ChangeRequestRequest>(ChangeBody(), ("note", new string('a', 301))), "Note");
    }

    private static Dictionary<string, object?> RevisedBody() => new(OfferBody()) { ["reason"] = "Diwali week rate" };

    [Fact]
    public void Revised_valid_passes() => Passes(Revised, Req<RevisedOfferRequest>(RevisedBody()));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Revised_empty_reason_fails(string reason) =>
        Fails(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("reason", reason)), "Reason");

    [Fact]
    public void Revised_reason_limit_is_300()
    {
        Passes(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("reason", new string('a', 300))));
        Fails(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("reason", new string('a', 301))), "Reason");
    }

    [Fact]
    public void Revised_keeps_the_offer_rules()
    {
        Fails(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("checkOut", "2026-11-01")), "CheckOut");
        Fails(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("lines", Array.Empty<object>())), "Lines");
        Fails(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("lines", new[] { Line(price: 0) })), "Lines");
    }

    [Fact]
    public void Revised_change_request_id_must_not_be_empty()
    {
        Passes(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("changeRequestId", Guid.NewGuid())));
        Passes(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("changeRequestId", null)));
        Fails(Revised, Req<RevisedOfferRequest>(RevisedBody(), ("changeRequestId", Guid.Empty)), "ChangeRequestId");
    }

    [Fact]
    public void Offer_counter_offer_id_must_not_be_empty()
    {
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("counterOfferId", Guid.NewGuid())));
        Passes(Offer, Req<SendTripOfferRequest>(OfferBody(), ("counterOfferId", null)));
        Fails(Offer, Req<SendTripOfferRequest>(OfferBody(), ("counterOfferId", Guid.Empty)), "CounterOfferId");
    }
}
