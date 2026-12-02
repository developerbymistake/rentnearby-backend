namespace RentNearBy.Core.Interfaces;

public enum OtpTake
{
    Missing,
    Wrong,
    Match,
}

// One try per sent code: the stored code is read and deleted in one step, so a wrong try burns it and two parallel
// tries cannot both see it. Codes are sent with IOtpService.SendOtpAsync in the same namespace.
public interface IOtpOnceService
{
    Task<OtpTake> TakeOtpAsync(string phoneNumber, string otp, string keyNamespace);
}
