using FluentValidation;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Models;

namespace RentNearBy.Api.Validators;

public class UpdatePhotoSafetyRequestValidator : AbstractValidator<UpdatePhotoSafetyRequest>
{
    public UpdatePhotoSafetyRequestValidator()
    {
        RuleFor(x => x.Enabled).NotNull().WithMessage("Enabled is required");
        RuleFor(x => x.Threshold).NotNull().WithMessage("Threshold is required")
            .InclusiveBetween(PhotoSafetyRules.MinThreshold, PhotoSafetyRules.MaxThreshold)
            .WithMessage(FormattableString.Invariant(
                $"Threshold must be from {PhotoSafetyRules.MinThreshold} to {PhotoSafetyRules.MaxThreshold}"));
        RuleFor(x => x.Reason).MaximumLength(PhotoSafetyRules.ReasonMaxLength).When(x => x.Reason != null)
            .WithMessage($"Reason must be at most {PhotoSafetyRules.ReasonMaxLength} characters");
    }
}
