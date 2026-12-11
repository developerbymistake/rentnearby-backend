using FluentValidation;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Api.Validators;

public class PhoneOnboardingRequestValidator : AbstractValidator<PhoneOnboardingRequest>
{
    public PhoneOnboardingRequestValidator()
    {
        RuleFor(x => x.PhoneNumber)
            .NotEmpty().WithMessage("Phone number is required")
            .Matches(@"^[6-9][0-9]{9}\z").WithMessage("Phone number must be a valid 10-digit Indian mobile number");

        RuleFor(x => x.Name)
            .NotEmpty().WithMessage("Name is required")
            .MaximumLength(100).WithMessage("Name cannot exceed 100 characters");

        RuleFor(x => x.Gender)
            .Must(g => g is not null && SocialGenders.All.Contains(g)).WithMessage("Select your gender");

        // The 18+ rule is the handler's: it answers with the typed Under18 error.
        RuleFor(x => x).Must(x => x.BirthMonth is { } month && x.BirthYear is { } year && SocialRules.IsValidBirth(year, month))
            .WithMessage("Select your birth month and year");

        RuleFor(x => x.Username)
            .MaximumLength(40).WithMessage("Please verify your phone number again.");
    }
}
