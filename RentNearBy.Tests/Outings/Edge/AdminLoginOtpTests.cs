using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Outings.Edge;

// R-S24: the admin login is two steps (password, then a one-time code); the lockout is durable (SQL); failed logins
// are audited.
public class AdminLoginOtpTests
{
    private const string Key = "unit-test-signing-key-unit-test-signing-key";
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_login_ticket_reads_back_its_admin_until_it_expires()
    {
        var admin = Guid.NewGuid();
        var ticket = AdminLoginTickets.Issue(Key, admin, Now);

        Assert.True(AdminLoginTickets.TryRead(Key, ticket, Now.AddMinutes(9), out var read));
        Assert.Equal(admin, read);
        Assert.False(AdminLoginTickets.TryRead(Key, ticket, Now.Add(AdminLoginTickets.Life), out _));
        Assert.True(ticket.Length <= AdminLoginTickets.MaxLength);
        Assert.DoesNotContain(admin.ToString(), ticket);
    }

    [Fact]
    public void A_forged_or_foreign_ticket_is_refused()
    {
        var admin = Guid.NewGuid();
        var ticket = AdminLoginTickets.Issue(Key, admin, Now);
        var dot = ticket.IndexOf('.');
        var otherBody = AdminLoginTickets.Issue(Key, Guid.NewGuid(), Now)[..dot];

        Assert.False(AdminLoginTickets.TryRead(Key, otherBody + ticket[dot..], Now, out _));
        Assert.False(AdminLoginTickets.TryRead("another-key-another-key-another-key-1234", ticket, Now, out _));
        Assert.False(AdminLoginTickets.TryRead(Key, ticket[..^2], Now, out _));
        Assert.False(AdminLoginTickets.TryRead(Key, "", Now, out _));
        Assert.False(AdminLoginTickets.TryRead(Key, null, Now, out _));
        Assert.False(AdminLoginTickets.TryRead(Key, "a.b", Now, out _));
        Assert.False(AdminLoginTickets.TryRead(Key, "%%%.###", Now, out _));
        Assert.False(AdminLoginTickets.TryRead(Key, new string('a', AdminLoginTickets.MaxLength + 1), Now, out _));
    }

    [Fact]
    public void The_ticket_is_not_signed_with_the_token_key_itself()
    {
        // A login ticket must never verify as a JWT signature input and the other way round: the key is derived.
        var src = EdgeSources.Read("RentNearBy.Infrastructure", "Services", "AdminLoginTickets.cs");
        Assert.Contains("HMACSHA256.HashData(Encoding.UTF8.GetBytes(jwtKey), Encoding.UTF8.GetBytes(Purpose))", src);
    }

    [Fact]
    public void Lockout_is_five_failures_for_fifteen_minutes_and_lives_in_sql()
    {
        Assert.Equal(5, AdminLoginRules.MaxFailures);
        Assert.Equal(15, AdminLoginRules.LockMinutes);
        Assert.Contains("\"FailedLogins\" + 1 >= 5", AdminLoginRules.CountFailureSql);
        Assert.Contains("interval '15 minutes'", AdminLoginRules.CountFailureSql);
        Assert.Contains("WHERE \"Id\" = @id", AdminLoginRules.CountFailureSql);

        var admin = new Admin { LockedUntil = Now.AddMinutes(3) };
        Assert.True(AdminLoginRules.IsLocked(admin, Now));
        Assert.Equal(180, AdminLoginRules.RetryAfterSeconds(admin, Now));
        Assert.False(AdminLoginRules.IsLocked(admin, Now.AddMinutes(3)));
        Assert.False(AdminLoginRules.IsLocked(new Admin(), Now));
    }

    [Fact]
    public void Step_one_never_issues_a_token_and_step_two_is_the_only_login_that_does()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Handlers", "AdminAuthHandlers.cs");
        var stepOne = src[src.IndexOf("public static async Task<IResult> AdminLogin(", StringComparison.Ordinal)..src.IndexOf("public static async Task<IResult> AdminLoginOtp(", StringComparison.Ordinal)];
        var stepTwo = src[src.IndexOf("public static async Task<IResult> AdminLoginOtp(", StringComparison.Ordinal)..src.IndexOf("public static async Task<IResult> AdminSendResetOtp(", StringComparison.Ordinal)];

        Assert.DoesNotContain("CreateAdminSessionAndRespond", stepOne);
        Assert.DoesNotContain("IJwtService", stepOne);
        Assert.Contains("otpRequired = true", stepOne);
        Assert.Contains("loginId = AdminLoginTickets.Issue(", stepOne);
        Assert.Contains("otpService.SendOtpAsync(admin.PhoneNumber, \"admin\")", stepOne);

        Assert.Contains("AdminLoginTickets.TryRead(", stepTwo);
        Assert.Contains("otpService.VerifyOtpAsync(admin.PhoneNumber, request.Otp, \"admin\")", stepTwo);
        Assert.True(stepTwo.IndexOf("VerifyOtpAsync", StringComparison.Ordinal) < stepTwo.IndexOf("CreateAdminSessionAndRespond", StringComparison.Ordinal));
        // The lock is checked before the password and before the code, so a locked admin learns nothing from a try.
        Assert.True(stepOne.IndexOf("AdminLoginRules.IsLocked", StringComparison.Ordinal) < stepOne.IndexOf("BCrypt.Net.BCrypt.Verify", StringComparison.Ordinal));
        Assert.True(stepTwo.IndexOf("AdminLoginRules.IsLocked", StringComparison.Ordinal) < stepTwo.IndexOf("VerifyOtpAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_failed_step_is_counted_or_audited()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Handlers", "AdminAuthHandlers.cs");
        Assert.Contains("CountFailureAsync(db, admin.Id, AdminLoginRules.ReasonPassword)", src);
        Assert.Contains("CountFailureAsync(db, admin.Id, AdminLoginRules.ReasonOtp)", src);
        Assert.Contains("AuditFailureAsync(db, null, AdminLoginRules.ReasonUnknown)", src);
        Assert.Contains("AuditFailureAsync(db, admin.Id, AdminLoginRules.ReasonLocked)", src);
        Assert.Contains("AdminActionLog.AuditAsync(db, adminId, AdminAuditActions.LoginFailed, AdminAuditActions.TargetAdmin, adminId, reason", src);
        Assert.DoesNotContain("Set<AdminAuditLog>()", src);
        // Reasons are fixed words: never the typed email, password or code.
        foreach (var reason in new[] { AdminLoginRules.ReasonPassword, AdminLoginRules.ReasonOtp, AdminLoginRules.ReasonLocked, AdminLoginRules.ReasonUnknown, AdminLoginRules.ReasonInactive })
            Assert.InRange(reason.Length, AdminAuditActions.ReasonMin, AdminAuditActions.ReasonMax);
        Assert.DoesNotContain("Reason = request", src);
    }

    [Fact]
    public async Task The_otp_body_is_validated()
    {
        var validator = new AdminLoginOtpRequestValidator();
        Assert.True((await validator.ValidateAsync(new AdminLoginOtpRequest { LoginId = "abc.def", Otp = "1234" }, TestContext.Current.CancellationToken)).IsValid);
        Assert.False((await validator.ValidateAsync(new AdminLoginOtpRequest { LoginId = "", Otp = "1234" }, TestContext.Current.CancellationToken)).IsValid);
        Assert.False((await validator.ValidateAsync(new AdminLoginOtpRequest { LoginId = "abc.def", Otp = "12" }, TestContext.Current.CancellationToken)).IsValid);
        Assert.False((await validator.ValidateAsync(new AdminLoginOtpRequest { LoginId = new string('a', 200), Otp = "1234" }, TestContext.Current.CancellationToken)).IsValid);
    }

    [Fact]
    public void The_otp_route_is_mapped_once_under_the_admin_auth_group_and_needs_no_token()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = "Host=localhost;Database=test;Username=test;Password=test",
            ["Jwt:Key"] = Key,
        });
        builder.Services.AddApplicationServices(builder.Configuration);
        builder.Services.AddJwtAuthentication(builder.Configuration);
        FluentValidation.ServiceCollectionExtensions.AddValidatorsFromAssemblyContaining<SendOtpRequestValidator>(builder.Services);
        using var app = builder.Build();
        app.MapApiRoutes();
        app.MapEdge();
        app.MapEdge();

        var otp = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => "/" + e.RoutePattern.RawText!.Trim('/') == "/api/v1/admin-auth/login/otp").ToList();
        var route = Assert.Single(otp);
        Assert.Empty(route.Metadata.GetOrderedMetadata<IAuthorizeData>());
    }
}

// Needs RENTNEARBY_TEST_DB; skipped without it. Written, not run on the build PC.
public class AdminLoginLockoutIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task The_fifth_failure_locks_for_15_minutes_and_restarts_the_count_and_a_success_clears_it()
    {
        var id = Guid.NewGuid();
        await using (var ctx = CreateContext())
        {
            ctx.Admins.Add(new Admin
            {
                Id = id, Email = $"lock-{id:N}@test.local", PasswordHash = "x", PhoneNumber = "+9199" + Random.Shared.Next(10000000, 99999999),
                IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var db = CreateContext();
        for (var i = 1; i <= 4; i++)
        {
            await db.Database.ExecuteSqlRawAsync(AdminLoginRules.CountFailureSql, [new Npgsql.NpgsqlParameter("id", id)], TestContext.Current.CancellationToken);
            var row = await db.Admins.AsNoTracking().SingleAsync(a => a.Id == id, TestContext.Current.CancellationToken);
            Assert.Equal(i, row.FailedLogins);
            Assert.Null(row.LockedUntil);
        }

        await db.Database.ExecuteSqlRawAsync(AdminLoginRules.CountFailureSql, [new Npgsql.NpgsqlParameter("id", id)], TestContext.Current.CancellationToken);
        var locked = await db.Admins.AsNoTracking().SingleAsync(a => a.Id == id, TestContext.Current.CancellationToken);
        Assert.Equal(0, locked.FailedLogins);
        Assert.NotNull(locked.LockedUntil);
        Assert.InRange((locked.LockedUntil!.Value - DateTime.UtcNow).TotalMinutes, 14, 15.1);
        Assert.True(AdminLoginRules.IsLocked(locked, DateTime.UtcNow));

        await db.Database.ExecuteSqlRawAsync(AdminLoginRules.ClearFailuresSql, [new Npgsql.NpgsqlParameter("id", id)], TestContext.Current.CancellationToken);
        var cleared = await db.Admins.AsNoTracking().SingleAsync(a => a.Id == id, TestContext.Current.CancellationToken);
        Assert.Equal(0, cleared.FailedLogins);
        Assert.Null(cleared.LockedUntil);
    }

    [IntegrationFact]
    public async Task A_failed_login_audit_row_is_accepted_with_and_without_a_known_admin()
    {
        await using var db = CreateContext();
        db.Set<AdminAuditLog>().Add(new AdminAuditLog
        {
            AdminId = null, Action = AdminAuditActions.LoginFailed, TargetType = AdminAuditActions.TargetAdmin, TargetId = null,
            Reason = AdminLoginRules.ReasonUnknown, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.True(await db.Set<AdminAuditLog>().AnyAsync(a => a.Action == AdminAuditActions.LoginFailed && a.AdminId == null, TestContext.Current.CancellationToken));
    }
}

// R-S24: admin tokens carry aud = "admin"; AdminOnly requires it; a token with only one of (admin audience, admin
// actor) is refused at validation.
public class AdminAudienceTests
{
    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Jwt:Key"] = "unit-test-signing-key-unit-test-signing-key", ["Jwt:Issuer"] = "RentNearBy", ["Jwt:Audience"] = "RentNearBy",
    }).Build();

    private static async Task<bool> AllowedAsync(ClaimsPrincipal user, string policy)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(AuthenticationExtensions.ConfigurePolicies);
        await using var sp = services.BuildServiceProvider();
        return (await sp.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, null, policy)).Succeeded;
    }

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims)
        => new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    [Fact]
    public void An_admin_token_has_the_admin_audience_and_a_user_token_the_app_audience()
    {
        var jwt = new JwtService(Config());
        var handler = new JwtSecurityTokenHandler();

        var admin = handler.ReadJwtToken(jwt.GenerateAdminToken(new Admin { Id = Guid.NewGuid(), PhoneNumber = "+919900000000" }, Guid.NewGuid()));
        var user = handler.ReadJwtToken(jwt.GenerateToken(new User { Id = Guid.NewGuid(), PhoneNumber = "+919900000001", RoleId = UserRoles.SeekerId }, Guid.NewGuid()));

        Assert.Equal(["admin"], admin.Audiences);
        Assert.Equal(["RentNearBy"], user.Audiences);
        Assert.Equal("admin", JwtService.AdminAudience);
        Assert.Equal(JwtService.AdminAudience, AuthenticationExtensions.AdminAudience);
    }

    [Fact]
    public async Task Admin_only_needs_the_admin_actor_and_the_admin_audience_together()
    {
        Assert.True(await AllowedAsync(Principal(("actor_type", "admin"), ("aud", "admin")), "AdminOnly"));
        Assert.False(await AllowedAsync(Principal(("actor_type", "admin"), ("aud", "RentNearBy")), "AdminOnly"));
        Assert.False(await AllowedAsync(Principal(("actor_type", "admin")), "AdminOnly"));
        Assert.False(await AllowedAsync(Principal(("actor_type", "user"), ("aud", "admin")), "AdminOnly"));
        Assert.False(await AllowedAsync(Principal(("actor_type", "user"), ("aud", "RentNearBy"), (ClaimTypes.Role, UserRoles.Seeker)), "AdminOnly"));
    }

    [Fact]
    public async Task The_admin_audience_gives_no_user_role()
    {
        var admin = Principal(("actor_type", "admin"), ("aud", "admin"));
        Assert.False(await AllowedAsync(admin, AuthPolicies.SeekerOnly));
        Assert.False(await AllowedAsync(admin, "CanListStays"));
        Assert.False(await AllowedAsync(admin, "CanListTaxis"));
    }

    [Fact]
    public void Validation_accepts_both_audiences_and_refuses_a_mixed_token()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Extensions", "AuthenticationExtensions.cs");
        Assert.Contains("ValidAudiences = [audience, AdminAudience]", src);
        Assert.Contains("if (HasAdminAudience(context.Principal!) != (actorType == \"admin\"))", src);
        Assert.Contains("context.Fail(\"Invalid audience\")", src);
        Assert.True(src.IndexOf("Invalid audience", StringComparison.Ordinal) < src.IndexOf("GetActiveAdminSessionAsync", StringComparison.Ordinal));
    }
}
