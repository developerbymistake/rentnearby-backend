using FluentValidation;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Api.Validators;

// 400 rules of the traveller bodies (contract section 5). Error code = error.type the handler answers with. Rules that
// need the stored outing (its kind, its dates, days in the past, the sections an event allows) stay in
// TaxiRequestCreateRules: an event taxi may have every section off (in-city ride to the event).
public class CreateTaxiRequestValidator : AbstractValidator<CreateTaxiRequestDto>
{
    public CreateTaxiRequestValidator()
    {
        RuleFor(x => x.ClientRequestId)
            .Must(id => id != Guid.Empty)
            .When(x => x.ClientRequestId != null)
            .WithMessage("Invalid request id");

        RuleFor(x => x.Seats)
            .Must(TaxiRequestSeats.IsValid)
            .WithMessage(TaxiRequestCreateRules.SeatsMessage);

        RuleFor(x => x.Sightseeing.Dates)
            .Must(d => d != null && d.Count is >= 1 and <= TaxiRequestCreateRules.MaxSightseeingDates && d.Distinct().Count() == d.Count)
            .When(x => x.Sightseeing?.On == true)
            .WithErrorCode(SocialErrorTypes.SightseeingDatesInvalid)
            .WithMessage(SocialErrorTypes.MessageOf(SocialErrorTypes.SightseeingDatesInvalid));
    }
}

public class CancelTaxiRequestValidator : AbstractValidator<CancelTaxiRequestDto>
{
    public CancelTaxiRequestValidator()
    {
        RuleFor(x => x.Reason)
            .Must(r => r != null && RequestEndReasons.TravellerChoices.Contains(r))
            .WithMessage(TaxiRequestCreateRules.ReasonMessage);

        RuleFor(x => x.Chip)
            .Must(ReasonChips.IsValid)
            .When(x => x.Chip != null)
            .WithMessage(TaxiRequestCreateRules.ChipMessage);
    }
}

public class RateTaxiRequestValidator : AbstractValidator<RateTaxiRequestDto>
{
    public const string StarsMessage = "Rating must be 1 to 5 stars";

    public RateTaxiRequestValidator()
    {
        RuleFor(x => x.Stars).InclusiveBetween(1, 5).WithMessage(StarsMessage);
    }
}
