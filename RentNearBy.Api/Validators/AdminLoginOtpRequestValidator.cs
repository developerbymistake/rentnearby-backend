using FluentValidation;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Api.Validators;

public class AdminLoginOtpRequestValidator : AbstractValidator<AdminLoginOtpRequest>
{
    public AdminLoginOtpRequestValidator()
    {
        RuleFor(x => x.LoginId)
            .NotEmpty().WithMessage("Login step is required")
            .MaximumLength(AdminLoginTickets.MaxLength).WithMessage("Login step is not valid");

        RuleFor(x => x.Otp)
            .NotEmpty().WithMessage("OTP is required")
            .Length(4).WithMessage("OTP must be 4 digits");
    }
}
