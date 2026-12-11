using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services;

// Daily ceiling on login codes to numbers that have no account (OTP bombing spends money on strangers' numbers).
// Callers never send an existing account's number here, so a spent cap cannot stop anybody from logging in.
public sealed class OtpNewNumberCap(IRateLimitService limiter, IConfiguration configuration, IOtpCapAlert alert, ILogger<OtpNewNumberCap> logger)
{
    public const string ConfigKey = "Otp:NewNumberDailyCap";
    public const string Key = "otp:send:newnumber:day";
    public const int DefaultMax = 500;
    public const int WarnPercent = 80;
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    public const string IpConfigKey = "Otp:IpHourlyMax";
    public const int DefaultIpMax = 10;

    // Codes one address may ask for per hour (many phones can share one carrier address). Unset or below 1 = the default.
    public int IpMax => int.TryParse(configuration[IpConfigKey], out var max) && max > 0 ? max : DefaultIpMax;

    // Unset, blank or not a number from 0 up = the default; 0 stops codes to new numbers.
    public int Max => int.TryParse(configuration[ConfigKey], out var max) && max >= 0 ? max : DefaultMax;

    // The permit joins the caller's lease: a failed send gives it back.
    public async Task<RateLimitResult> TakeAsync(RateLimitPermits lease)
    {
        var max = Max;
        if (max == 0)
        {
            await lease.ReleaseAllAsync();
            await WarnAsync(100, max);
            return new RateLimitResult(false, 0, TimeSpan.FromHours(1));
        }

        var result = await lease.TakeAsync(Key, max, Window);
        var used = result.IsAllowed ? max - result.RemainingAttempts : max;
        if (used >= max) await WarnAsync(100, max);
        else if (used * 100L >= (long)max * WarnPercent) await WarnAsync(WarnPercent, max);
        return result;
    }

    // Once per level per window, across instances.
    private async Task WarnAsync(int percent, int max)
    {
        if (!(await limiter.CheckAsync($"otp:newnumber:warned:{percent}", 1, Window)).IsAllowed) return;
        logger.LogWarning("otp.newnumber.cap {Percent} percent of {Max} codes to new numbers used in 24 h", percent, max);
        alert.Raise(percent, max);
    }
}

public interface IOtpCapAlert
{
    // Best effort and off the request path: never throws, never waited for.
    void Raise(int percent, int max);
}
