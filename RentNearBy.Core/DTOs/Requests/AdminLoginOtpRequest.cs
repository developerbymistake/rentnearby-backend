namespace RentNearBy.Core.DTOs.Requests;

// Step 2 of the admin login: the loginId answered by POST /admin-auth/login and the one-time code sent to the admin's phone.
public class AdminLoginOtpRequest
{
    public string LoginId { get; set; } = string.Empty;
    public string Otp { get; set; } = string.Empty;
}
