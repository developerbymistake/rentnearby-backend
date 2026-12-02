using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// One case per 400 rule of the traveller bodies. The error code carries the contract error type.
public class TaxiRequestValidatorsTests
{
    private static CreateTaxiRequestDto Valid() => new()
    {
        ClientRequestId = Guid.NewGuid(),
        Pickup = new CreateTaxiPickupDto { On = true, CityKey = 6377270 },
        Sightseeing = new CreateTaxiSightseeingDto { On = true, Dates = [D(0), D(1), D(3)] },
        Drop = new CreateTaxiDropDto { On = true, SameAsPickup = true },
        Seats = 4,
        SharePlaces = true,
    };

    private static DateOnly D(int offset) => new DateOnly(2026, 12, 18).AddDays(offset);

    private static string? Code(CreateTaxiRequestDto body)
    {
        var result = new CreateTaxiRequestValidator().Validate(body);
        return result.IsValid ? null : result.Errors[0].ErrorCode;
    }

    [Fact]
    public void A_valid_create_passes() => Assert.Null(Code(Valid()));

    // An event taxi may have every section off (in-city ride to the event): the sections rule needs the outing and lives in
    // TaxiRequestCreateRules.
    [Fact]
    public void All_sections_off_passes_the_validator()
    {
        var body = Valid();
        body.Pickup.On = false;
        body.Sightseeing.On = false;
        body.Drop.On = false;
        Assert.Null(Code(body));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(13)]
    public void Seats_other_than_4_6_7_12_are_refused(int seats)
    {
        var body = Valid();
        body.Seats = seats;
        var result = new CreateTaxiRequestValidator().Validate(body);
        Assert.Equal(TaxiRequestCreateRules.SeatsMessage, Assert.Single(result.Errors).ErrorMessage);
    }

    // O2: 12 = Tempo Traveller.
    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(12)]
    public void Seats_4_6_7_and_12_pass_the_validator(int seats)
    {
        var body = Valid();
        body.Seats = seats;
        Assert.True(new CreateTaxiRequestValidator().Validate(body).IsValid);
    }

    [Fact]
    public void Empty_sightseeing_dates_are_SightseeingDatesInvalid()
    {
        var body = Valid();
        body.Sightseeing.Dates = [];
        Assert.Equal(SocialErrorTypes.SightseeingDatesInvalid, Code(body));
    }

    [Fact]
    public void More_than_six_dates_are_SightseeingDatesInvalid()
    {
        var body = Valid();
        body.Sightseeing.Dates = Enumerable.Range(0, 7).Select(D).ToList();
        Assert.Equal(SocialErrorTypes.SightseeingDatesInvalid, Code(body));
        body.Sightseeing.Dates = Enumerable.Range(0, 6).Select(D).ToList();
        Assert.Null(Code(body));
    }

    [Fact]
    public void Repeated_sightseeing_date_is_SightseeingDatesInvalid()
    {
        var body = Valid();
        body.Sightseeing.Dates = [D(1), D(1)];
        Assert.Equal(SocialErrorTypes.SightseeingDatesInvalid, Code(body));
    }

    [Fact]
    public void Sightseeing_dates_are_not_checked_while_sightseeing_is_off()
    {
        var body = Valid();
        body.Sightseeing = new CreateTaxiSightseeingDto { On = false, Dates = [] };
        Assert.Null(Code(body));
    }

    [Fact]
    public void An_empty_client_request_id_is_refused()
    {
        var body = Valid();
        body.ClientRequestId = Guid.Empty;
        Assert.NotNull(Code(body));
    }

    [Fact]
    public void A_missing_client_request_id_is_allowed()
    {
        var body = Valid();
        body.ClientRequestId = null;
        Assert.Null(Code(body));
    }

    [Theory]
    [InlineData("TravellerCancelled", null, true)]
    [InlineData("PickupChanged", null, true)]
    [InlineData("TravellerCancelled", "ChangedPlan", true)]
    [InlineData("AdminCancelled", null, false)]
    [InlineData("", null, false)]
    [InlineData("TravellerCancelled", "Rude", false)]
    public void Cancel_body_rules(string reason, string? chip, bool valid)
        => Assert.Equal(valid, new CancelTaxiRequestValidator().Validate(new CancelTaxiRequestDto { Reason = reason, Chip = chip }).IsValid);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void Rating_is_1_to_5_stars(int stars, bool valid)
        => Assert.Equal(valid, new RateTaxiRequestValidator().Validate(new RateTaxiRequestDto { Stars = stars }).IsValid);
}
