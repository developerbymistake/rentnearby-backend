using FluentValidation;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Social;
using TravelRules = RentNearBy.Core.Models.Outings.TripTravelRules;

namespace RentNearBy.Api.Validators;

// Shape of PUT /trips/{id}/travel before any read. Error code = error.type; the date rules need the stored outing and stay
// in TripTravelRules.Check.
public class TravelRequestValidator : AbstractValidator<TravelRequest>
{
    public TravelRequestValidator()
    {
        RuleFor(x => x.Version)
            .GreaterThanOrEqualTo(1)
            .WithErrorCode(SocialErrorTypes.InvalidPlan)
            .WithMessage(SocialErrorTypes.MessageOf(SocialErrorTypes.InvalidPlan));

        RuleFor(x => x)
            .Must(x => TravelRules.PeopleValid(x.Adults, x.Children))
            .WithErrorCode(SocialErrorTypes.PeopleInvalid)
            .WithMessage(SocialErrorTypes.MessageOf(SocialErrorTypes.PeopleInvalid));

        RuleFor(x => x.When!.Mode)
            .Must(m => m is "exact" or "rough")
            .When(x => x.When is not null)
            .WithErrorCode(SocialErrorTypes.InvalidPlan)
            .WithMessage(SocialErrorTypes.MessageOf(SocialErrorTypes.InvalidPlan));
    }
}
