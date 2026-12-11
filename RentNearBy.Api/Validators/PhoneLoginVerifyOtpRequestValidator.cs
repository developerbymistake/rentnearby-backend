using FluentValidation;
using RentNearBy.Core.DTOs.Requests;

namespace RentNearBy.Api.Validators;

public class PhoneLoginVerifyOtpRequestValidator : AbstractValidator<PhoneLoginVerifyOtpRequest>
{
    public PhoneLoginVerifyOtpRequestValidator()
    {
        RuleFor(x => x.PhoneNumber)
            .NotEmpty().WithMessage("Phone number is required")
            .Matches(@"^[6-9][0-9]{9}\z").WithMessage("Phone number must be a valid 10-digit Indian mobile number");

        RuleFor(x => x.Otp)
            .NotEmpty().WithMessage("OTP is required")
            .Length(4).WithMessage("OTP must be 4 digits");
    }
}
