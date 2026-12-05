using System.Security.Claims;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class AdminAuthHandlers
{
    private static readonly TimeSpan OtpWindow = TimeSpan.FromMinutes(10);
    private const int OtpSendMax = 3;
    private const int OtpVerifyMax = 5;
    private static readonly TimeSpan LoginWindow = TimeSpan.FromMinutes(10);
    private const int LoginMax = 5;
    private const int LoginIpMax = 20;

    // Step 1 of 2: email + password. A correct pair sends a one-time code to the phone of that admin and answers
    // {otpRequired: true, loginId}; the token is issued only by step 2 (AdminLoginOtp).
    public static async Task<IResult> AdminLogin(
        AdminLoginRequest request,
        IValidator<AdminLoginRequest> validator,
        IUnitOfWork unitOfWork,
        ApplicationDbContext db,
        IConfiguration configuration,
        IRateLimitService rateLimiter,
        IOtpService otpService,
        HttpContext httpContext)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        // Keyed on the lowercased email so a caller cannot dodge the limit by varying case;
        // the lookup of AdminRepository.GetByEmailAsync is already case-insensitive.
        if (await LimitedAsync(rateLimiter, httpContext, $"admin_login:{request.Email.ToLowerInvariant()}", LoginMax, LoginWindow) is { } limited)
            return limited;
        if (await LimitedAsync(rateLimiter, httpContext, IpKey(httpContext), LoginIpMax, LoginWindow) is { } ipLimited)
            return ipLimited;

        var now = DateTime.UtcNow;
        var admin = await unitOfWork.Admins.GetByEmailAsync(request.Email);
        if (admin == null)
        {
            await AuditFailureAsync(db, null, AdminLoginRules.ReasonUnknown);
            return BadRequestResponse("Invalid email or password", "InvalidCredentials");
        }
        if (AdminLoginRules.IsLocked(admin, now))
        {
            await AuditFailureAsync(db, admin.Id, AdminLoginRules.ReasonLocked);
            return Locked(httpContext, admin, now);
        }
        if (!BCrypt.Net.BCrypt.Verify(request.Password, admin.PasswordHash))
        {
            await CountFailureAsync(db, admin.Id, AdminLoginRules.ReasonPassword);
            return BadRequestResponse("Invalid email or password", "InvalidCredentials");
        }

        if (!admin.IsActive)
        {
            await AuditFailureAsync(db, admin.Id, AdminLoginRules.ReasonInactive);
            return ForbiddenResponse("Admin account is inactive. Contact support.");
        }

        if (await LimitedAsync(rateLimiter, httpContext, $"admin_otp:send:{admin.PhoneNumber}", OtpSendMax, OtpWindow) is { } sendLimited)
            return sendLimited;
        if (!await otpService.SendOtpAsync(admin.PhoneNumber, "admin"))
            return ErrorResponse(503, "Could not send the code. Try again.", "OtpSendFailed");

        return OkResponse(new
        {
            otpRequired = true,
            loginId = AdminLoginTickets.Issue(JwtKey(configuration), admin.Id, now),
            expiresInSeconds = (int)AdminLoginTickets.Life.TotalSeconds,
        });
    }

    // Step 2 of 2: the loginId of step 1 + the one-time code. Only here a session and a token are created.
    public static async Task<IResult> AdminLoginOtp(
        AdminLoginOtpRequest request,
        IValidator<AdminLoginOtpRequest> validator,
        IUnitOfWork unitOfWork,
        ApplicationDbContext db,
        IConfiguration configuration,
        IJwtService jwtService,
        IRateLimitService rateLimiter,
        IOtpService otpService,
        HttpContext httpContext)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        if (await LimitedAsync(rateLimiter, httpContext, IpKey(httpContext), LoginIpMax, LoginWindow) is { } ipLimited)
            return ipLimited;

        var now = DateTime.UtcNow;
        if (!AdminLoginTickets.TryRead(JwtKey(configuration), request.LoginId, now, out var adminId))
            return BadRequestResponse("Sign in again.", "LoginExpired");

        var admin = await unitOfWork.Admins.GetByIdAsync(adminId);
        if (admin == null || !admin.IsActive)
            return BadRequestResponse("Sign in again.", "LoginExpired");
        if (AdminLoginRules.IsLocked(admin, now))
        {
            await AuditFailureAsync(db, admin.Id, AdminLoginRules.ReasonLocked);
            return Locked(httpContext, admin, now);
        }

        if (await LimitedAsync(rateLimiter, httpContext, $"admin_otp:verify:{admin.PhoneNumber}", OtpVerifyMax, OtpWindow) is { } verifyLimited)
            return verifyLimited;

        if (!await otpService.VerifyOtpAsync(admin.PhoneNumber, request.Otp, "admin"))
        {
            await CountFailureAsync(db, admin.Id, AdminLoginRules.ReasonOtp);
            return BadRequestResponse("Invalid OTP", "InvalidOtp");
        }

        await db.Database.ExecuteSqlRawAsync(AdminLoginRules.ClearFailuresSql, new Npgsql.NpgsqlParameter("id", admin.Id));
        return await CreateAdminSessionAndRespond(admin, unitOfWork, jwtService);
    }

    // Password reset, step 1. Always the same 200: an unknown email, an inactive admin and a spent send limit look alike.
    public static async Task<IResult> AdminSendResetOtp(
        AdminSendResetOtpRequest request,
        IValidator<AdminSendResetOtpRequest> validator,
        IUnitOfWork unitOfWork,
        ApplicationDbContext db,
        IRateLimitService rateLimiter,
        IOtpService otpService,
        HttpContext httpContext)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        if (await LimitedAsync(rateLimiter, httpContext, ResetIpKey(httpContext), LoginIpMax, LoginWindow) is { } ipLimited)
            return ipLimited;

        var admin = await unitOfWork.Admins.GetByEmailAsync(request.Email);
        if (admin != null && admin.IsActive && await TakeResetSendAsync(db, admin.Id))
            await otpService.SendOtpAsync(admin.PhoneNumber, AdminResetRules.OtpNamespace);

        return OkResponse(new { message = "If this email is registered, an OTP has been sent." });
    }

    // Password reset, step 2. It changes the password and ends every admin session; it NEVER issues a session or a token:
    // the admin signs in through AdminLogin + AdminLoginOtp. One try per sent code (a wrong try burns it).
    public static async Task<IResult> AdminResetPassword(
        AdminResetPasswordRequest request,
        IValidator<AdminResetPasswordRequest> validator,
        IUnitOfWork unitOfWork,
        IRateLimitService rateLimiter,
        IOtpOnceService otpOnce,
        ApplicationDbContext db,
        HttpContext httpContext)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        if (await LimitedAsync(rateLimiter, httpContext, ResetIpKey(httpContext), LoginIpMax, LoginWindow) is { } ipLimited)
            return ipLimited;

        var admin = await unitOfWork.Admins.GetByEmailAsync(request.Email);
        if (admin == null || !admin.IsActive)
            return InvalidResetCode();
        if (await ResetCountAsync(db, admin.Id, AdminAuditActions.PasswordResetFailed) >= AdminResetRules.FailMax)
            return InvalidResetCode();

        var take = await otpOnce.TakeOtpAsync(admin.PhoneNumber, request.Otp, AdminResetRules.OtpNamespace);
        if (take == OtpTake.Wrong)
            await AdminActionLog.AuditAsync(db, admin.Id, AdminAuditActions.PasswordResetFailed, AdminAuditActions.TargetAdmin, admin.Id, AdminResetRules.ReasonWrongCode, CancellationToken.None);
        if (take != OtpTake.Match)
            return InvalidResetCode();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            admin.FailedLogins = 0;
            admin.LockedUntil = null;
            admin.PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword, 12);
            admin.UpdatedAt = DateTime.UtcNow;
            await unitOfWork.Admins.UpdateAsync(admin);
            await unitOfWork.SaveChangesAsync();
            await unitOfWork.AdminSessions.DeleteAllAdminSessionsAsync(admin.Id);
            await AdminActionLog.AuditAsync(db, admin.Id, AdminAuditActions.PasswordReset, AdminAuditActions.TargetAdmin, admin.Id, AdminResetRules.ReasonDone, CancellationToken.None);
            await tx.CommitAsync();
        }

        return OkResponse(new { message = "Password changed. Sign in with your new password." });
    }

    public static async Task<IResult> AdminLogout(ClaimsPrincipal principal, IUnitOfWork unitOfWork)
    {
        var adminIdClaim = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(adminIdClaim, out var adminId))
            return UnauthorizedResponse();

        var sessionIdClaim = principal.FindFirst("session_id")?.Value;
        if (Guid.TryParse(sessionIdClaim, out var sessionId))
        {
            var session = await unitOfWork.AdminSessions.GetByIdAsync(sessionId);
            if (session != null && session.AdminId == adminId)
            {
                // Soft-revoke (not delete) — same reasoning as AuthHandlers.Logout.
                session.IsActive = false;
                session.LoggedOutAt = DateTime.UtcNow;
                await unitOfWork.AdminSessions.UpdateAsync(session);
                await unitOfWork.SaveChangesAsync();
            }
        }
        return OkResponse(new { message = "Logged out successfully" });
    }

    private static async Task<IResult> CreateAdminSessionAndRespond(Admin admin, IUnitOfWork unitOfWork, IJwtService jwtService)
    {
        await unitOfWork.AdminSessions.DeleteAllAdminSessionsAsync(admin.Id);

        var session = new AdminSession
        {
            Id = Guid.NewGuid(),
            AdminId = admin.Id,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(365)
        };
        await unitOfWork.AdminSessions.AddAsync(session);
        await unitOfWork.SaveChangesAsync();

        var token = jwtService.GenerateAdminToken(admin, session.Id);
        return OkResponse(new
        {
            token,
            admin = new { id = admin.Id, email = admin.Email, phoneNumber = admin.PhoneNumber, name = admin.Name }
        });
    }

    internal static bool TryGetAdminId(ClaimsPrincipal principal, out Guid adminId)
    {
        adminId = Guid.Empty;
        var value = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return value != null && Guid.TryParse(value, out adminId);
    }

    private static string JwtKey(IConfiguration configuration)
        => configuration["Jwt:Key"] ?? throw new InvalidOperationException("JWT Key not configured");

    private static string IpKey(HttpContext httpContext)
        => $"admin_login:ip:{OutingRateLimits.IpKey(SocialHttp.ClientIp(httpContext))}";

    private static string ResetIpKey(HttpContext httpContext)
        => $"admin_reset:ip:{OutingRateLimits.IpKey(SocialHttp.ClientIp(httpContext))}";

    private static IResult InvalidResetCode() => BadRequestResponse("Invalid or expired OTP", "InvalidOtp");

    // The send limit lives in SQL: under the admin row lock the sends of the window are counted and this one is recorded.
    private static async Task<bool> TakeResetSendAsync(ApplicationDbContext db, Guid adminId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(AdminResetRules.LockAdminSql, new Npgsql.NpgsqlParameter("id", adminId));
        var allowed = await ResetCountAsync(db, adminId, AdminAuditActions.PasswordResetSent) < AdminResetRules.SendMax;
        if (allowed)
            await AdminActionLog.AuditAsync(db, adminId, AdminAuditActions.PasswordResetSent, AdminAuditActions.TargetAdmin, adminId, AdminResetRules.ReasonSent, CancellationToken.None);
        await tx.CommitAsync();
        return allowed;
    }

    private static Task<int> ResetCountAsync(ApplicationDbContext db, Guid adminId, string action)
        => db.Database.SqlQueryRaw<int>(AdminResetRules.CountSql, new Npgsql.NpgsqlParameter("id", adminId), new Npgsql.NpgsqlParameter("action", action)).SingleAsync();

    private static async Task<IResult?> LimitedAsync(IRateLimitService rateLimiter, HttpContext httpContext, string key, int max, TimeSpan window)
    {
        var rl = await rateLimiter.CheckAsync(key, max, window);
        if (rl.IsAllowed) return null;
        httpContext.Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling((rl.RetryAfter ?? window).TotalSeconds)).ToString();
        return TooManyRequestsResponse(httpContext);
    }

    private static IResult Locked(HttpContext httpContext, Admin admin, DateTime now)
    {
        httpContext.Response.Headers["Retry-After"] = AdminLoginRules.RetryAfterSeconds(admin, now).ToString();
        return ErrorResponse(429, "Too many wrong tries. Try again later.", "AdminLoginLocked");
    }

    // The failure and its audit row are one transaction: the count never moves without its record.
    private static async Task CountFailureAsync(ApplicationDbContext db, Guid adminId, string reason)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(AdminLoginRules.CountFailureSql, new Npgsql.NpgsqlParameter("id", adminId));
        await AuditFailureAsync(db, adminId, reason);
        await tx.CommitAsync();
    }

    // AdminActionLog is the one writer of AdminAuditLog; a failed login has no admin principal yet.
    private static Task AuditFailureAsync(ApplicationDbContext db, Guid? adminId, string reason)
        => AdminActionLog.AuditAsync(db, adminId, AdminAuditActions.LoginFailed, AdminAuditActions.TargetAdmin, adminId, reason, CancellationToken.None);
}
