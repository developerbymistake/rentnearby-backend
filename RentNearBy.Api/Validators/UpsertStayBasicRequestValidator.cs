using FluentValidation;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;

namespace RentNearBy.Api.Validators;

public class UpsertStayBasicRequestValidator : AbstractValidator<UpsertStayBasicRequest>
{
    public UpsertStayBasicRequestValidator()
    {
        RuleFor(x => x.Name)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Stay name is required")
            .Must(n => n!.Trim().Length is >= 2 and <= 80).WithMessage("Stay name must be 2 to 80 characters");

        RuleFor(x => x.StayTypeId)
            .NotEmpty().WithMessage("Stay type is required");

        RuleFor(x => x.Facilities)
            .Must(f => f!.Count <= StayFacilities.All.Length).WithMessage("Too many facilities")
            .Must(f => f!.All(v => StayFacilities.All.Contains(v))).WithMessage("Unknown facility")
            .When(x => x.Facilities != null);

        RuleFor(x => x.Description)
            .MaximumLength(300).WithMessage("Description must not exceed 300 characters")
            // D-16 / FB-28: saved live at once, so a phone number is refused here (Draft too).
            .Must(v => !PhoneGuard.HasPhone(v)).WithMessage(OwnerErrorTypes.MessageOf(OwnerErrorTypes.PhoneNotAllowed))
            .WithErrorCode(OwnerErrorTypes.PhoneNotAllowed)
            .When(x => x.Description != null);

        RuleFor(x => x.Latitude)
            .InclusiveBetween(-90, 90).WithMessage("Invalid latitude");

        RuleFor(x => x.Longitude)
            .InclusiveBetween(-180, 180).WithMessage("Invalid longitude");

        RuleFor(x => x.Address)
            .NotEmpty().WithMessage("Address is required")
            .MaximumLength(500).WithMessage("Address must not exceed 500 characters");

        RuleFor(x => x.Landmark)
            .Cascade(CascadeMode.Stop)
            .Must(v => v!.Trim().Length is >= 2 and <= 120).WithMessage("Landmark must be 2 to 120 characters")
            .Must(v => !PhoneGuard.HasPhone(v)).WithMessage(OwnerErrorTypes.MessageOf(OwnerErrorTypes.PhoneNotAllowed))
            .WithErrorCode(OwnerErrorTypes.PhoneNotAllowed)
            .When(x => x.Landmark != null);

        RuleFor(x => x.DistrictId)
            .NotEmpty().WithMessage("District is required");

        RuleFor(x => x.RegistrationTypeId)
            .NotEmpty().WithMessage(StayRegistrationRules.TypeRequiredMessage);

        // Shape only; the per-type (Udyam) rule needs the type row and runs in the handler. null = keep.
        RuleFor(x => x.RegistrationNumber)
            .Must(v => StayRegistrationRules.RegistrationPattern.IsMatch(StayRegistrationRules.NormalizeRegistration(v)))
            .WithMessage(StayRegistrationRules.RegistrationInvalidMessage)
            .When(x => x.RegistrationNumber != null);

        RuleFor(x => x.Gstin)
            .Must(v => StayRegistrationRules.IsValidGstin(StayRegistrationRules.NormalizeGstin(v)))
            .WithMessage(StayRegistrationRules.GstinInvalidMessage)
            .When(x => !string.IsNullOrWhiteSpace(x.Gstin));

        RuleFor(x => x.RegistrationOtherName)
            .Must(v => StayRegistrationRules.IsValidOtherName(StayRegistrationRules.NormalizeOtherName(v)))
            .WithMessage(StayRegistrationRules.OtherNameInvalidMessage)
            .When(x => !string.IsNullOrWhiteSpace(x.RegistrationOtherName));
    }
}
