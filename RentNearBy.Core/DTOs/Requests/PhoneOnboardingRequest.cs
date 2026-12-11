namespace RentNearBy.Core.DTOs.Requests;

public class PhoneOnboardingRequest
{
    public string PhoneNumber { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    // Male / Female / Other (SocialGenders), required; saved on the account.
    public string? Gender { get; set; }
    // Required; under 18 = Under18 and no account. Saved on the account.
    public int? BirthMonth { get; set; }
    public int? BirthYear { get; set; }
    // The username verify-otp returned to the caller who passed the OTP; proves this caller verified the phone.
    public string? Username { get; set; }
}
