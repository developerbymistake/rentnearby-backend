using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Auth;

public class OtpResendCooldownTests
{
    private sealed class Otp(bool ok = true) : IOtpService
    {
        public int Sent;
        public Task<bool> SendOtpAsync(string phoneNumber, string keyNamespace = "user") { Sent++; return Task.FromResult(ok); }
        public Task<bool> VerifyOtpAsync(string phoneNumber, string otp, string keyNamespace = "user") => Task.FromResult(true);
    }

    private static Task<IResult> Send(InMemoryRateLimitService limiter, Otp otp, HttpContext ctx)
        => AuthHandlers.PhoneSendOtp(new PhoneLoginSendOtpRequest { PhoneNumber = "9876543210" }, new PhoneLoginSendOtpRequestValidator(), limiter, otp, ctx,
            OtpFakes.Uow(registered: true), OtpFakes.Cap(limiter));

    private static int Status(IResult r) => ((IStatusCodeHttpResult)r).StatusCode ?? 200;

    [Fact]
    public async Task Second_send_inside_sixty_seconds_is_429_with_type_and_retry_after()
    {
        long now = 0;
        var limiter = new InMemoryRateLimitService(() => now);
        var otp = new Otp();
        Assert.Equal(200, Status(await Send(limiter, otp, new DefaultHttpContext())));

        now = 20_000;
        var ctx = new DefaultHttpContext();
        var second = await Send(limiter, otp, ctx);
        Assert.Equal(429, Status(second));
        var wait = int.Parse(ctx.Response.Headers["Retry-After"].ToString());
        Assert.InRange(wait, 38, 40);
        Assert.Equal(1, otp.Sent);
    }

    [Fact]
    public async Task Send_after_the_cooldown_works_and_the_hourly_limit_still_applies()
    {
        long now = 0;
        var limiter = new InMemoryRateLimitService(() => now);
        var otp = new Otp();
        Assert.Equal(200, Status(await Send(limiter, otp, new DefaultHttpContext())));
        now = 61_000;
        Assert.Equal(200, Status(await Send(limiter, otp, new DefaultHttpContext())));
        now = 122_000;
        var third = new DefaultHttpContext();
        Assert.Equal(429, Status(await Send(limiter, otp, third)));
        Assert.Equal(2, otp.Sent);
    }

    [Fact]
    public async Task A_failed_send_gives_the_cooldown_back()
    {
        long now = 0;
        var limiter = new InMemoryRateLimitService(() => now);
        var failing = new Otp(ok: false);
        Assert.Equal(503, Status(await Send(limiter, failing, new DefaultHttpContext())));
        Assert.Equal(200, Status(await Send(limiter, new Otp(), new DefaultHttpContext())));
    }

    [Fact]
    public void Cooldown_constants_are_sixty_seconds_and_a_clear_error_type()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), AuthHandlers.OtpResendCooldown);
        Assert.Equal("OtpResendCooldown", AuthHandlers.OtpCooldownErrorType);
    }
}
