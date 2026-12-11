using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using FluentValidation;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Owner.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class AuthHandlers
{
    private static readonly TimeSpan OtpWindow = TimeSpan.FromHours(1);
    private static readonly TimeSpan OtpUserDailyWindow = TimeSpan.FromHours(4);
    public static readonly TimeSpan OtpResendCooldown = TimeSpan.FromSeconds(60);
    public const string OtpCooldownKeyPrefix = "otp:cool:login:";
    public const string OtpCooldownErrorType = "OtpResendCooldown";
    private const int OtpSendMax = 2;
    private const int OtpUserDailySendMax = 2;
    private const int OtpVerifyMax = 3;
    private const string PhoneLoginNamespace = "phone_login";
    public const int OnboardPhoneMax = 5;
    public const int OnboardIpMax = 30;
    private static readonly TimeSpan OnboardWindow = TimeSpan.FromHours(1);

    public static async Task<IResult> PhoneSendOtp(
        PhoneLoginSendOtpRequest request,
        IValidator<PhoneLoginSendOtpRequest> validator,
        IRateLimitService rateLimiter,
        IOtpService otpService,
        HttpContext httpContext,
        IUnitOfWork unitOfWork,
        OtpNewNumberCap newNumberCap)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        // Resend cooldown: one send per phone per 60 s (the app shows the same countdown); a later denial gives it back.
        var sends = new RateLimitPermits(rateLimiter);
        var cooldown = await sends.TakeAsync($"{OtpCooldownKeyPrefix}{request.PhoneNumber}", 1, OtpResendCooldown);
        if (!cooldown.IsAllowed)
        {
            var wait = Math.Max(1, (int)Math.Ceiling(cooldown.RetryAfter!.Value.TotalSeconds));
            httpContext.Response.Headers["Retry-After"] = wait.ToString();
            return ErrorResponse(429, "Please wait before asking for a new code.", OtpCooldownErrorType, new { retryAfterSeconds = wait });
        }

        // Per-phone limit: 2 per hour
        var phoneLimitRl = await sends.TakeAsync($"otp:send:login:{request.PhoneNumber}", OtpSendMax, OtpWindow);
        if (!phoneLimitRl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)phoneLimitRl.RetryAfter!.Value.TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        // Per-IP limit (10 per hour unless configured), whatever the numbers and for existing accounts too. Its own lease:
        // a refusal by the daily cap must not give it back, or numbers could be probed without limit.
        var address = new RateLimitPermits(rateLimiter);
        var ipRl = await address.TakeAsync($"otp:send:ip:{SocialHttp.ClientIpKey(httpContext)}", newNumberCap.IpMax, OtpWindow);
        if (!ipRl.IsAllowed)
        {
            await sends.ReleaseAllAsync();
            httpContext.Response.Headers["Retry-After"] = ((int)ipRl.RetryAfter!.Value.TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        // Daily cap for numbers with no account only (the same test as the login): it never stops an existing user.
        if (!await unitOfWork.Users.IsPhoneVerifiedByAnyUserAsync(request.PhoneNumber))
        {
            var capRl = await newNumberCap.TakeAsync(sends);
            if (!capRl.IsAllowed)
            {
                httpContext.Response.Headers["Retry-After"] = ((int)capRl.RetryAfter!.Value.TotalSeconds).ToString();
                return TooManyRequestsResponse(httpContext);
            }
        }

        var sent = await otpService.SendOtpAsync(request.PhoneNumber, PhoneLoginNamespace);
        if (!sent)
        {
            await sends.ReleaseAllAsync();
            await address.ReleaseAllAsync();
            return Results.Problem("Could not send OTP. Please try again.", statusCode: 503);
        }

        return OkResponse(new { message = "OTP sent successfully" });
    }

    public static async Task<IResult> PhoneVerifyOtp(
        PhoneLoginVerifyOtpRequest request,
        IValidator<PhoneLoginVerifyOtpRequest> validator,
        IUnitOfWork unitOfWork,
        IJwtService jwtService,
        IRateLimitService rateLimiter,
        IOtpService otpService,
        HttpContext httpContext,
        IMemoryCache cache,
        IUsernameService usernames,
        [Microsoft.AspNetCore.Mvc.FromServices] ISessionCache? sessionCache = null)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        // Verify rate limit per phone
        var rl = await rateLimiter.CheckAsync($"otp:verify:login:{request.PhoneNumber}", OtpVerifyMax, OtpWindow);
        if (!rl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)rl.RetryAfter!.Value.TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        if (!await otpService.VerifyOtpAsync(request.PhoneNumber, request.Otp, PhoneLoginNamespace))
            return await InvalidOtpAsync(otpService, request.PhoneNumber, PhoneLoginNamespace);

        // Check if phone is already registered
        var existingUser = await unitOfWork.Users.GetByVerifiedPhoneAsync(request.PhoneNumber);
        if (existingUser != null)
        {
            if (!existingUser.IsActive)
                return ForbiddenResponse("Your account has been blocked. Contact admin.");

            return await CreateSessionAndRespond(existingUser, unitOfWork, jwtService, cache, usernames, sessionCache);
        }

        // New user — needs onboarding
        return OkResponse(new PhoneLoginResponse
        {
            NeedsOnboarding = true,
            Username = await usernames.ReserveForSignupAsync(request.PhoneNumber)
        });
    }

    public static async Task<IResult> PhoneCompleteOnboarding(
        PhoneOnboardingRequest request,
        IValidator<PhoneOnboardingRequest> validator,
        IUnitOfWork unitOfWork,
        IJwtService jwtService,
        IMemoryCache cache,
        IUsernameService usernames,
        IRateLimitService rateLimiter,
        HttpContext httpContext,
        IConfiguration configuration,
        [Microsoft.AspNetCore.Mvc.FromServices] RentNearBy.Infrastructure.Data.ApplicationDbContext? db = null,
        [Microsoft.AspNetCore.Mvc.FromServices] RentNearBy.Core.Interfaces.Friends.IReturningAccount? returning = null,
        [Microsoft.AspNetCore.Mvc.FromServices] ISessionCache? sessionCache = null)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        // Proof before the registered check, so the route cannot probe which numbers exist.
        var proof = await usernames.ClassifySignupAsync(request.PhoneNumber, request.Username);

        // Limits apply to calls without the bound proof.
        if (proof != SignupProof.Bound)
        {
            var ip = SocialHttp.ClientIpKey(httpContext);
            foreach (var (key, max) in new[] { ($"onboard:{request.PhoneNumber}", OnboardPhoneMax), ($"onboard:ip:{ip}", OnboardIpMax) })
            {
                var limit = await rateLimiter.CheckAsync(key, max, OnboardWindow);
                if (!limit.IsAllowed)
                {
                    httpContext.Response.Headers["Retry-After"] = ((int)Math.Ceiling(limit.RetryAfter!.Value.TotalSeconds)).ToString();
                    return TooManyRequestsResponse(httpContext);
                }
            }

            if (proof == SignupProof.None || !configuration.GetValue("Auth:AllowOnboardingWithoutProof", false))
                return BadRequestResponse("Please verify your phone number again.", "OtpRequired");
        }

        // Guard: phone already registered
        if (await unitOfWork.Users.IsPhoneVerifiedByAnyUserAsync(request.PhoneNumber))
            return ConflictResponse("This phone number is already registered. Please sign in.", "PhoneExists");

        // 18+ for every role, before anything is written: no account, and the same proof works for a corrected retry.
        if (!SocialRules.IsAdult(request.BirthYear!.Value, request.BirthMonth!.Value, IstTime.TodayIst(DateTime.UtcNow)))
            return SocialHttp.Error(SocialErrorTypes.Under18);

        var newUser = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = request.PhoneNumber,
            Name = request.Name,
            Gender = request.Gender,
            BirthMonth = (short)request.BirthMonth!.Value,
            BirthYear = (short)request.BirthYear!.Value,
            IsPhoneVerified = true,
            IsContactVisible = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        // A phone that deleted its account comes back with its identity, hold, blockers and bans, in the insert's transaction.
        await using var tx = db is not null && returning is not null
            ? await db.Database.BeginTransactionAsync()
            : null;
        try
        {
            await usernames.SaveNewUserAsync(newUser);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            if (tx is not null) await tx.RollbackAsync();
            return ConflictResponse("This phone number is already registered. Please sign in.", "PhoneExists");
        }
        if (tx is not null)
        {
            if (await returning!.ApplyAsync(newUser.Id, request.PhoneNumber) is { Ok: false } refused)
            {
                await tx.RollbackAsync();
                return RentNearBy.Api.Handlers.Social.SocialHttp.Error(refused.ErrorType!);
            }
            // A returning phone's record may have replaced values on the row (gender, birth, hold).
            await db!.Entry(newUser).ReloadAsync();
            await tx.CommitAsync();
        }

        return await CreateSessionAndRespond(newUser, unitOfWork, jwtService, cache, usernames, sessionCache);
    }

    private static async Task<IResult> InvalidOtpAsync(IOtpService otpService, string phoneNumber, string keyNamespace)
        => await otpService.HasOtpAsync(phoneNumber, keyNamespace)
            ? BadRequestResponse("Invalid OTP", "InvalidOtp")
            : ErrorResponse(400, "Invalid OTP", "InvalidOtp", new { reason = "expired" });

    private static async Task<IResult> CreateSessionAndRespond(User user, IUnitOfWork unitOfWork, IJwtService jwtService, IMemoryCache cache,
        IUsernameService usernames, ISessionCache? sessionCache = null)
    {
        await unitOfWork.Sessions.DeleteAllUserSessionsAsync(user.Id);
        await unitOfWork.DeviceTokens.DeleteByUserIdAsync(user.Id);

        var session = new Session
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(365)
        };
        await unitOfWork.Sessions.AddAsync(session);
        await unitOfWork.SaveChangesAsync();
        if (sessionCache is not null) await sessionCache.RemoveUserAsync(user.Id);

        var token = jwtService.GenerateToken(user, session.Id);
        var dto = await UsersHandlers.BuildUserDtoAsync(user, unitOfWork, cache, usernames);
        return OkResponse(new PhoneLoginResponse
        {
            NeedsOnboarding = false,
            Token = token,
            Username = dto.Username,
            User = dto
        });
    }

    public static async Task<IResult> SendOtp(
        SendOtpRequest request,
        IValidator<SendOtpRequest> validator,
        ClaimsPrincipal principal,
        IUnitOfWork unitOfWork,
        IRateLimitService rateLimiter,
        IOtpService otpService,
        HttpContext httpContext)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var currentUser = await unitOfWork.Users.GetByIdAsync(userId);
        if (currentUser == null) return NotFoundResponse("User not found");

        if (currentUser.IsPhoneVerified && currentUser.HasUsedPhoneChange)
            return ForbiddenResponse("Phone number change is no longer allowed.");

        if (await unitOfWork.Users.IsPhoneUsedByOtherUserAsync(request.PhoneNumber, userId))
            return ConflictResponse("This number is already registered to another account. Please use a different number.", "PhoneAlreadyClaimed");

        var sends = new RateLimitPermits(rateLimiter);
        var phoneLimitRl = await sends.TakeAsync($"otp:send:{request.PhoneNumber}", OtpSendMax, OtpWindow);
        if (!phoneLimitRl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)phoneLimitRl.RetryAfter!.Value.TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        var userDailyRl = await sends.TakeAsync($"otp:send:user:{userId}", OtpUserDailySendMax, OtpUserDailyWindow);
        if (!userDailyRl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)userDailyRl.RetryAfter!.Value.TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        var sent = await otpService.SendOtpAsync(request.PhoneNumber);
        if (!sent)
        {
            await sends.ReleaseAllAsync();
            return Results.Problem("Could not send OTP. Please try again.", statusCode: 503);
        }

        return OkResponse(new { message = "OTP sent successfully" });
    }

    public static async Task<IResult> VerifyPhone(
        VerifyPhoneRequest request,
        IValidator<VerifyPhoneRequest> validator,
        ClaimsPrincipal principal,
        IUnitOfWork unitOfWork,
        IRateLimitService rateLimiter,
        IOtpService otpService,
        HttpContext httpContext,
        IMemoryCache cache,
        IUsernameService usernames)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var rl = await rateLimiter.CheckAsync($"phone:verify:{userId}", OtpVerifyMax, OtpWindow);
        if (!rl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)rl.RetryAfter!.Value.TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        if (!await otpService.VerifyOtpAsync(request.PhoneNumber, request.Otp))
            return await InvalidOtpAsync(otpService, request.PhoneNumber, "user");

        var user = await unitOfWork.Users.GetByIdAsync(userId);
        if (user == null) return NotFoundResponse("User not found");

        if (await unitOfWork.Users.IsPhoneUsedByOtherUserAsync(request.PhoneNumber, userId))
            return ConflictResponse("This number is already registered to another account. Please use a different number.", "PhoneAlreadyClaimed");

        bool wasAlreadyVerified = user.IsPhoneVerified;

        user.PhoneNumber = request.PhoneNumber;
        user.IsPhoneVerified = true;
        if (wasAlreadyVerified) user.HasUsedPhoneChange = true;
        user.UpdatedAt = DateTime.UtcNow;

        await unitOfWork.Users.UpdateAsync(user);
        try
        {
            await unitOfWork.SaveChangesAsync();
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            return ConflictResponse("This number is already registered to another account. Please use a different number.", "PhoneAlreadyClaimed");
        }

        return OkResponse(await UsersHandlers.BuildUserDtoAsync(user, unitOfWork, cache, usernames));
    }

    public static async Task<IResult> Logout(ClaimsPrincipal principal, IUnitOfWork unitOfWork, Infrastructure.Data.ApplicationDbContext db,
        [Microsoft.AspNetCore.Mvc.FromServices] RentNearBy.Core.Interfaces.Social.IHubSessionRevoker? hubSessions = null)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        // Owner contract 6.1: one session per user, so logout also deletes every device token of the user in the same transaction
        // as the session revoke. The app repeats a logout it could not deliver, so the tokens go only when THIS call revoked the
        // session: a late repeat (past the cached session check) can never remove the tokens of a newer login.
        var revoked = false;
        await unitOfWork.BeginTransactionAsync();
        try
        {
            if (Guid.TryParse(principal.FindFirst("session_id")?.Value, out var sessionId))
            {
                // Soft-revoke (not delete) so the row survives as the user's last-known session for support/audit purposes;
                // the next login wipes it (see CreateSessionAndRespond).
                var now = DateTime.UtcNow;
                revoked = await db.Sessions
                    .Where(s => s.Id == sessionId && s.UserId == userId && s.IsActive)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false).SetProperty(x => x.LoggedOutAt, now)) == 1;
            }
            if (revoked) await DeviceTokenCleanup.DeleteAllAsync(db, userId);
            await unitOfWork.CommitTransactionAsync();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }
        // Social chat sockets of this account end after the commit (contract 3.1).
        if (revoked && hubSessions != null) await hubSessions.RevokeAsync(userId, "loggedOut");
        return OkResponse(new { message = "Logged out successfully" });
    }
}
