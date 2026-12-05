namespace RentNearBy.Core.Interfaces;

public interface IOtpService
{
    Task<bool> SendOtpAsync(string phoneNumber, string keyNamespace = "user");
    Task<bool> VerifyOtpAsync(string phoneNumber, string otp, string keyNamespace = "user");
    // false = no code is stored (expired or already used). Read after a failed verify.
    Task<bool> HasOtpAsync(string phoneNumber, string keyNamespace = "user") => Task.FromResult(true);
}
