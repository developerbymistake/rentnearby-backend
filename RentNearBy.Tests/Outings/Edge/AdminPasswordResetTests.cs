using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Outings.Edge;

// The real WhatsAppOtpService on its in-memory store; the HTTP call is answered here and the sent code is read from it.
internal sealed class OtpRig : HttpMessageHandler
{
    public List<string> SentCodes { get; } = [];
    public WhatsAppOtpService Service { get; }

    public OtpRig()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WhatsApp:PhoneNumberId"] = "1", ["WhatsApp:AccessToken"] = "t",
        }).Build();
        Service = new WhatsAppOtpService(new HttpClient(this), new MemoryCache(new MemoryCacheOptions()), NullLogger<WhatsAppOtpService>.Instance, config);
    }

    public string Last => SentCodes[^1];

    public static string Other(string code) => code == "1234" ? "4321" : "1234";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var code = doc.RootElement.GetProperty("template").GetProperty("components")[0].GetProperty("parameters")[0].GetProperty("text").GetString()!;
        lock (SentCodes) SentCodes.Add(code);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}

// SEC-1: a password reset code is good for ONE try, lives apart from the login code, and the reset signs nobody in.
public class AdminPasswordResetTests
{
    private const string Phone = "+919900001111";
    private const string Ns = AdminResetRules.OtpNamespace;

    [Fact]
    public async Task A_wrong_try_burns_the_code_so_the_right_code_no_longer_works()
    {
        var rig = new OtpRig();
        await rig.Service.SendOtpAsync(Phone, Ns);

        Assert.Equal(OtpTake.Wrong, await rig.Service.TakeOtpAsync(Phone, OtpRig.Other(rig.Last), Ns));
        Assert.Equal(OtpTake.Missing, await rig.Service.TakeOtpAsync(Phone, rig.Last, Ns));
    }

    [Fact]
    public async Task The_right_code_works_exactly_once()
    {
        var rig = new OtpRig();
        await rig.Service.SendOtpAsync(Phone, Ns);

        Assert.Equal(OtpTake.Match, await rig.Service.TakeOtpAsync(Phone, rig.Last, Ns));
        Assert.Equal(OtpTake.Missing, await rig.Service.TakeOtpAsync(Phone, rig.Last, Ns));
    }

    [Fact]
    public async Task Of_many_parallel_tries_only_one_sees_the_code()
    {
        var rig = new OtpRig();
        await rig.Service.SendOtpAsync(Phone, Ns);
        var code = rig.Last;

        var takes = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => rig.Service.TakeOtpAsync(Phone, code, Ns))));

        Assert.Equal(1, takes.Count(t => t == OtpTake.Match));
        Assert.Equal(63, takes.Count(t => t == OtpTake.Missing));
    }

    [Fact]
    public async Task No_code_sent_is_missing_and_a_code_of_another_phone_is_not_taken()
    {
        var rig = new OtpRig();
        Assert.Equal(OtpTake.Missing, await rig.Service.TakeOtpAsync(Phone, "1234", Ns));

        await rig.Service.SendOtpAsync("+919900002222", Ns);
        Assert.Equal(OtpTake.Missing, await rig.Service.TakeOtpAsync(Phone, rig.Last, Ns));
        Assert.Equal(OtpTake.Match, await rig.Service.TakeOtpAsync("+919900002222", rig.Last, Ns));
    }

    [Fact]
    public async Task A_reset_try_never_touches_the_login_code_and_a_reset_send_never_replaces_it()
    {
        var rig = new OtpRig();
        await rig.Service.SendOtpAsync(Phone, "admin");
        var login = rig.Last;
        await rig.Service.SendOtpAsync(Phone, Ns);
        var reset = rig.Last;

        Assert.Equal(OtpTake.Wrong, await rig.Service.TakeOtpAsync(Phone, OtpRig.Other(reset), Ns));
        Assert.True(await rig.Service.VerifyOtpAsync(Phone, login, "admin"));
        Assert.NotEqual("admin", Ns);
        Assert.NotEqual("user", Ns);
    }

    // The user OTP flow is not changed: a wrong try keeps the code, the right one then still verifies.
    [Fact]
    public async Task The_user_code_still_survives_a_wrong_try()
    {
        var rig = new OtpRig();
        await rig.Service.SendOtpAsync(Phone);

        Assert.False(await rig.Service.VerifyOtpAsync(Phone, OtpRig.Other(rig.Last)));
        Assert.True(await rig.Service.VerifyOtpAsync(Phone, rig.Last));
        Assert.False(await rig.Service.VerifyOtpAsync(Phone, rig.Last));
    }

    [Fact]
    public void The_reset_limits_are_three_sends_and_three_wrong_codes_a_day_counted_in_sql()
    {
        Assert.Equal(3, AdminResetRules.SendMax);
        Assert.Equal(3, AdminResetRules.FailMax);
        Assert.Equal(24, AdminResetRules.WindowHours);
        Assert.Contains("FROM \"AdminAuditLog\"", AdminResetRules.CountSql);
        Assert.Contains("\"AdminId\" = @id AND \"Action\" = @action", AdminResetRules.CountSql);
        Assert.Contains("interval '24 hours'", AdminResetRules.CountSql);
        Assert.Contains("FOR UPDATE", AdminResetRules.LockAdminSql);
        foreach (var action in new[] { AdminAuditActions.PasswordResetSent, AdminAuditActions.PasswordResetFailed, AdminAuditActions.PasswordReset })
        {
            Assert.InRange(action.Length, 1, AdminAuditActions.ActionMax);
            Assert.DoesNotContain(action, AdminAuditActions.ReasonRequired);
        }
        foreach (var reason in new[] { AdminResetRules.ReasonSent, AdminResetRules.ReasonWrongCode, AdminResetRules.ReasonDone })
            Assert.InRange(reason.Length, AdminAuditActions.ReasonMin, AdminAuditActions.ReasonMax);
    }

    [Fact]
    public void The_reset_route_never_issues_a_session_or_a_token()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Handlers", "AdminAuthHandlers.cs");
        var send = src[src.IndexOf("public static async Task<IResult> AdminSendResetOtp(", StringComparison.Ordinal)..src.IndexOf("public static async Task<IResult> AdminResetPassword(", StringComparison.Ordinal)];
        var reset = src[src.IndexOf("public static async Task<IResult> AdminResetPassword(", StringComparison.Ordinal)..src.IndexOf("public static async Task<IResult> AdminLogout(", StringComparison.Ordinal)];

        foreach (var slice in new[] { send, reset })
        {
            Assert.DoesNotContain("CreateAdminSessionAndRespond", slice);
            Assert.DoesNotContain("IJwtService", slice);
            Assert.DoesNotContain("GenerateAdminToken", slice);
            // CancellationToken is the .NET cancel type, not a credential: it is the only other word let through.
            Assert.DoesNotContain("token", slice.Replace("or a token", "", StringComparison.Ordinal).Replace("CancellationToken", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("AdminSessions.AddAsync", slice);
            // The login lockout and the login code are not the reset's: a stranger cannot lock or disturb the login here.
            Assert.DoesNotContain("CountFailureAsync", slice);
            Assert.DoesNotContain("\"admin\"", slice);
            Assert.DoesNotContain("admin_otp:", slice);
        }

        // The only caller of the session maker is step 2 of the login.
        Assert.Equal(2, src.Split("CreateAdminSessionAndRespond(").Length - 1);

        Assert.Contains("otpService.SendOtpAsync(admin.PhoneNumber, AdminResetRules.OtpNamespace)", send);
        Assert.Contains("TakeResetSendAsync(db, admin.Id)", send);
        Assert.True(send.IndexOf("TakeResetSendAsync", StringComparison.Ordinal) < send.IndexOf("SendOtpAsync", StringComparison.Ordinal));
        Assert.DoesNotContain("TooManyRequestsResponse", send);

        Assert.Contains("otpOnce.TakeOtpAsync(admin.PhoneNumber, request.Otp, AdminResetRules.OtpNamespace)", reset);
        Assert.DoesNotContain("VerifyOtpAsync", reset);
        Assert.True(reset.IndexOf("AdminResetRules.FailMax", StringComparison.Ordinal) < reset.IndexOf("TakeOtpAsync", StringComparison.Ordinal));
        Assert.True(reset.IndexOf("TakeOtpAsync", StringComparison.Ordinal) < reset.IndexOf("HashPassword", StringComparison.Ordinal));
        Assert.Contains("DeleteAllAdminSessionsAsync(admin.Id)", reset);
    }

    [Fact]
    public void Both_otp_faces_are_the_one_whatsapp_service()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Extensions", "ServiceCollectionExtensions.cs");
        Assert.Contains("services.AddHttpClient<IOtpService, WhatsAppOtpService>();", src);
        Assert.Contains("services.AddHttpClient<IOtpOnceService, WhatsAppOtpService>();", src);
        Assert.True(typeof(IOtpOnceService).IsAssignableFrom(typeof(WhatsAppOtpService)));
    }
}

// Needs RENTNEARBY_TEST_DB; skipped without it. Written, not run on the build PC.
public class AdminPasswordResetIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private const string OldPassword = "old-password-1";
    private const string NewPassword = "new-password-2";

    private async Task<Admin> SeedAsync(bool withSession = false)
    {
        var id = Guid.NewGuid();
        var admin = new Admin
        {
            Id = id, Email = $"reset-{id:N}@test.local", PasswordHash = BCrypt.Net.BCrypt.HashPassword(OldPassword, 4),
            PhoneNumber = "+9198" + Random.Shared.Next(10000000, 99999999), IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        await using var ctx = CreateContext();
        ctx.Admins.Add(admin);
        if (withSession)
            ctx.AdminSessions.Add(new AdminSession { Id = Guid.NewGuid(), AdminId = id, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(30) });
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        return admin;
    }

    private async Task<IResult> SendAsync(OtpRig rig, string email)
    {
        await using var ctx = CreateContext();
        return await AdminAuthHandlers.AdminSendResetOtp(new AdminSendResetOtpRequest { Email = email }, new AdminSendResetOtpRequestValidator(),
            new UnitOfWork(ctx), ctx, new RecordingLimiter(), rig.Service, new DefaultHttpContext());
    }

    private async Task<IResult> ResetAsync(OtpRig rig, string email, string otp)
    {
        await using var ctx = CreateContext();
        return await AdminAuthHandlers.AdminResetPassword(new AdminResetPasswordRequest { Email = email, Otp = otp, NewPassword = NewPassword },
            new AdminResetPasswordRequestValidator(), new UnitOfWork(ctx), new RecordingLimiter(), rig.Service, ctx, new DefaultHttpContext());
    }

    private static string Json(IResult result) => JsonSerializer.Serialize(((IValueHttpResult)result).Value);

    // One member of the envelope (Data or Error), without the timestamp.
    private static string Part(IResult result, string member)
    {
        using var doc = JsonDocument.Parse(Json(result));
        return doc.RootElement.GetProperty(member).GetRawText();
    }

    private async Task<Admin> ReadAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await ctx.Admins.AsNoTracking().SingleAsync(a => a.Id == id, TestContext.Current.CancellationToken);
    }

    private async Task<int> AuditCountAsync(Guid id, string action)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<AdminAuditLog>().CountAsync(a => a.AdminId == id && a.Action == action, TestContext.Current.CancellationToken);
    }

    [IntegrationFact]
    public async Task The_right_code_changes_the_password_ends_every_session_and_returns_no_token()
    {
        var admin = await SeedAsync(withSession: true);
        var rig = new OtpRig();
        Assert.Equal(200, EdgeHttp.Status(await SendAsync(rig, admin.Email)));

        var result = await ResetAsync(rig, admin.Email, rig.Last);

        Assert.Equal(200, EdgeHttp.Status(result));
        var json = Json(result);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(admin.Id.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(admin.PhoneNumber, json);
        var after = await ReadAsync(admin.Id);
        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, after.PasswordHash));
        await using var ctx = CreateContext();
        Assert.False(await ctx.AdminSessions.AnyAsync(s => s.AdminId == admin.Id, TestContext.Current.CancellationToken));
        Assert.Equal(1, await AuditCountAsync(admin.Id, AdminAuditActions.PasswordReset));
        // The used code is gone too.
        Assert.Equal(400, EdgeHttp.Status(await ResetAsync(rig, admin.Email, rig.Last)));
    }

    [IntegrationFact]
    public async Task A_wrong_code_burns_the_code_keeps_the_password_and_never_counts_as_a_failed_login()
    {
        var admin = await SeedAsync();
        var rig = new OtpRig();
        await SendAsync(rig, admin.Email);

        Assert.Equal(400, EdgeHttp.Status(await ResetAsync(rig, admin.Email, OtpRig.Other(rig.Last))));
        Assert.Equal(400, EdgeHttp.Status(await ResetAsync(rig, admin.Email, rig.Last)));

        var after = await ReadAsync(admin.Id);
        Assert.True(BCrypt.Net.BCrypt.Verify(OldPassword, after.PasswordHash));
        Assert.Equal(0, after.FailedLogins);
        Assert.Null(after.LockedUntil);
        Assert.Equal(1, await AuditCountAsync(admin.Id, AdminAuditActions.PasswordResetFailed));
        Assert.Equal(0, await AuditCountAsync(admin.Id, AdminAuditActions.LoginFailed));
    }

    [IntegrationFact]
    public async Task Tries_with_no_code_sent_write_nothing_and_cannot_lock_the_admin_out()
    {
        var admin = await SeedAsync();
        var rig = new OtpRig();

        for (var i = 0; i < 10; i++)
            Assert.Equal(400, EdgeHttp.Status(await ResetAsync(rig, admin.Email, "1234")));

        Assert.Equal(0, await AuditCountAsync(admin.Id, AdminAuditActions.PasswordResetFailed));
        var after = await ReadAsync(admin.Id);
        Assert.Equal(0, after.FailedLogins);
        Assert.Null(after.LockedUntil);

        await SendAsync(rig, admin.Email);
        Assert.Equal(200, EdgeHttp.Status(await ResetAsync(rig, admin.Email, rig.Last)));
    }

    [IntegrationFact]
    public async Task Only_three_codes_a_day_are_sent_and_every_answer_looks_the_same()
    {
        var admin = await SeedAsync();
        var rig = new OtpRig();
        var answers = new List<string>();

        for (var i = 0; i < 6; i++)
        {
            var result = await SendAsync(rig, admin.Email);
            Assert.Equal(200, EdgeHttp.Status(result));
            answers.Add(Part(result, "Data"));
        }
        var unknown = await SendAsync(rig, $"nobody-{Guid.NewGuid():N}@test.local");

        Assert.Equal(AdminResetRules.SendMax, rig.SentCodes.Count);
        Assert.Equal(AdminResetRules.SendMax, await AuditCountAsync(admin.Id, AdminAuditActions.PasswordResetSent));
        Assert.Single(answers.Distinct());
        Assert.Equal(200, EdgeHttp.Status(unknown));
        Assert.Equal(answers[0], Part(unknown, "Data"));
    }

    [IntegrationFact]
    public async Task Parallel_sends_cannot_pass_the_daily_limit()
    {
        var admin = await SeedAsync();
        var rig = new OtpRig();

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => SendAsync(rig, admin.Email))));

        Assert.Equal(AdminResetRules.SendMax, rig.SentCodes.Count);
        Assert.Equal(AdminResetRules.SendMax, await AuditCountAsync(admin.Id, AdminAuditActions.PasswordResetSent));
    }

    [IntegrationFact]
    public async Task After_three_wrong_codes_even_the_right_code_is_refused_for_the_day()
    {
        var admin = await SeedAsync();
        var rig = new OtpRig();
        for (var i = 0; i < AdminResetRules.FailMax; i++)
        {
            await SendAsync(rig, admin.Email);
            Assert.Equal(400, EdgeHttp.Status(await ResetAsync(rig, admin.Email, OtpRig.Other(rig.Last))));
        }

        // A code that exists although the send limit is spent (stored directly): the wrong-code limit still refuses it.
        await rig.Service.SendOtpAsync(admin.PhoneNumber, AdminResetRules.OtpNamespace);
        Assert.Equal(400, EdgeHttp.Status(await ResetAsync(rig, admin.Email, rig.Last)));

        Assert.True(BCrypt.Net.BCrypt.Verify(OldPassword, (await ReadAsync(admin.Id)).PasswordHash));
        Assert.Equal(AdminResetRules.FailMax, await AuditCountAsync(admin.Id, AdminAuditActions.PasswordResetFailed));
    }

    [IntegrationFact]
    public async Task An_unknown_email_and_a_wrong_code_get_the_same_answer()
    {
        var admin = await SeedAsync();
        var rig = new OtpRig();
        await SendAsync(rig, admin.Email);

        var wrong = await ResetAsync(rig, admin.Email, OtpRig.Other(rig.Last));
        var unknown = await ResetAsync(rig, $"nobody-{Guid.NewGuid():N}@test.local", "1234");

        Assert.Equal(400, EdgeHttp.Status(wrong));
        Assert.Equal(400, EdgeHttp.Status(unknown));
        Assert.Equal(Part(wrong, "Error"), Part(unknown, "Error"));
        Assert.Contains("InvalidOtp", Part(wrong, "Error"));
    }
}
