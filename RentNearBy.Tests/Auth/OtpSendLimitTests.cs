using System.Net;
using System.Reflection;
using System.Text;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Auth;

internal static class OtpFakes
{
    public class Users : DispatchProxy
    {
        public Func<string, bool> Registered = _ => false;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.Name == nameof(IUserRepository.IsPhoneVerifiedByAnyUserAsync)
                ? Task.FromResult(Registered((string)args![0]!))
                : throw new NotSupportedException(method.Name);
    }

    public class Work : DispatchProxy
    {
        public IUserRepository Repo = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.Name == "get_Users" ? Repo : throw new NotSupportedException(method.Name);
    }

    public static IUnitOfWork Uow(bool registered = false, Func<string, bool>? by = null)
    {
        var users = DispatchProxy.Create<IUserRepository, Users>();
        ((Users)users).Registered = by ?? (_ => registered);
        var work = DispatchProxy.Create<IUnitOfWork, Work>();
        ((Work)work).Repo = users;
        return work;
    }

    public sealed class Alert : IOtpCapAlert
    {
        public readonly List<int> Raised = [];
        public void Raise(int percent, int max) => Raised.Add(percent);
    }

    public sealed class Logger : ILogger<OtpNewNumberCap>
    {
        public readonly List<(LogLevel Level, string Line)> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
            => Lines.Add((level, format(state, ex)));
    }

    public static OtpNewNumberCap Cap(IRateLimitService limiter, string? max = null, Alert? alert = null, ILogger<OtpNewNumberCap>? log = null, string? ipMax = null)
        => new(limiter, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [OtpNewNumberCap.ConfigKey] = max,
                [OtpNewNumberCap.IpConfigKey] = ipMax,
            }).Build(),
            alert ?? new Alert(), log ?? NullLogger<OtpNewNumberCap>.Instance);
}

public class OtpSendLimitTests
{
    private sealed class Otp : IOtpService
    {
        public bool Ok = true;
        public int Sent;
        public Task<bool> SendOtpAsync(string phoneNumber, string keyNamespace = "user") { Sent++; return Task.FromResult(Ok); }
        public Task<bool> VerifyOtpAsync(string phoneNumber, string otp, string keyNamespace = "user") => Task.FromResult(true);
    }

    private static string Phone(int i) => $"98765{i:D5}";

    private static async Task<int> Send(IRateLimitService limiter, Otp otp, string phone, OtpNewNumberCap cap,
        string ip = "203.0.113.9", IUnitOfWork? uow = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        var result = await AuthHandlers.PhoneSendOtp(new PhoneLoginSendOtpRequest { PhoneNumber = phone },
            new PhoneLoginSendOtpRequestValidator(), limiter, otp, ctx, uow ?? OtpFakes.Uow(), cap);
        var status = ((IStatusCodeHttpResult)result).StatusCode ?? 200;
        if (status == 429) Assert.True(int.Parse(ctx.Response.Headers["Retry-After"].ToString()) > 0);
        return status;
    }

    [Fact]
    public async Task One_address_sends_ten_codes_an_hour_whatever_the_numbers()
    {
        long now = 0;
        var limiter = new InMemoryRateLimitService(() => now);
        var (otp, cap) = (new Otp(), OtpFakes.Cap(limiter));

        for (var i = 0; i < OtpNewNumberCap.DefaultIpMax; i++) Assert.Equal(200, await Send(limiter, otp, Phone(i), cap));
        Assert.Equal(429, await Send(limiter, otp, Phone(10), cap));
        Assert.Equal(10, otp.Sent);
        Assert.Equal(200, await Send(limiter, otp, Phone(11), cap, "203.0.113.10"));

        // The refused number kept its cooldown and phone permits: another network can still reach it at once.
        Assert.Equal(200, await Send(limiter, otp, Phone(10), cap, "198.51.100.1"));

        now = 3_600_001;
        Assert.Equal(200, await Send(limiter, otp, Phone(12), cap));
    }

    [Fact]
    public async Task Ipv6_addresses_of_one_64_network_share_the_limit()
    {
        var limiter = new InMemoryRateLimitService();
        var (otp, cap) = (new Otp(), OtpFakes.Cap(limiter));
        for (var i = 0; i < 10; i++) Assert.Equal(200, await Send(limiter, otp, Phone(i), cap, $"2001:db8:1:2::{i + 1:x}"));
        Assert.Equal(429, await Send(limiter, otp, Phone(10), cap, "2001:db8:1:2:aaaa::1"));
        Assert.Equal(200, await Send(limiter, otp, Phone(10), cap, "2001:db8:1:3::1"));
    }

    [Fact]
    public async Task A_failed_send_gives_the_address_and_daily_permits_back()
    {
        var limiter = new InMemoryRateLimitService();
        var (otp, cap) = (new Otp { Ok = false }, OtpFakes.Cap(limiter, "1"));
        for (var i = 0; i < 12; i++) Assert.Equal(503, await Send(limiter, otp, Phone(i), cap));
        otp.Ok = true;
        Assert.Equal(200, await Send(limiter, otp, Phone(0), cap));
    }

    [Fact]
    public async Task The_daily_cap_stops_new_numbers_only()
    {
        var limiter = new InMemoryRateLimitService();
        var otp = new Otp();
        var cap = OtpFakes.Cap(limiter, "2");
        var uow = OtpFakes.Uow(by: phone => phone == Phone(99));

        Assert.Equal(200, await Send(limiter, otp, Phone(1), cap, uow: uow));
        Assert.Equal(200, await Send(limiter, otp, Phone(2), cap, uow: uow));
        Assert.Equal(429, await Send(limiter, otp, Phone(3), cap, uow: uow));
        Assert.Equal(200, await Send(limiter, otp, Phone(99), cap, uow: uow));
        Assert.Equal(3, otp.Sent);
    }

    [Fact]
    public async Task Existing_accounts_do_not_count_toward_the_cap()
    {
        var limiter = new InMemoryRateLimitService();
        var (otp, cap) = (new Otp(), OtpFakes.Cap(limiter, "1"));
        var uow = OtpFakes.Uow(by: phone => phone == Phone(99));

        Assert.Equal(200, await Send(limiter, otp, Phone(99), cap, uow: uow));
        Assert.Equal(200, await Send(limiter, otp, Phone(1), cap, uow: uow));
    }

    [Fact]
    public async Task Eighty_and_hundred_percent_warn_and_alert_once_each()
    {
        var limiter = new InMemoryRateLimitService();
        var (alert, log) = (new OtpFakes.Alert(), new OtpFakes.Logger());
        var (otp, cap) = (new Otp(), OtpFakes.Cap(limiter, "5", alert, log));

        for (var i = 0; i < 3; i++) await Send(limiter, otp, Phone(i), cap);
        Assert.Empty(log.Lines);
        await Send(limiter, otp, Phone(3), cap);
        Assert.Equal([80], alert.Raised);
        await Send(limiter, otp, Phone(4), cap);
        await Send(limiter, otp, Phone(5), cap);
        await Send(limiter, otp, Phone(6), cap);

        Assert.Equal([80, 100], alert.Raised);
        Assert.Equal(2, log.Lines.Count);
        Assert.All(log.Lines, l => Assert.Equal(LogLevel.Warning, l.Level));
    }

    [Fact]
    public async Task A_cap_of_zero_closes_new_numbers_and_keeps_logins()
    {
        var limiter = new InMemoryRateLimitService();
        var (otp, cap) = (new Otp(), OtpFakes.Cap(limiter, "0"));
        Assert.Equal(429, await Send(limiter, otp, Phone(1), cap));
        Assert.Equal(200, await Send(limiter, otp, Phone(1), cap, uow: OtpFakes.Uow(registered: true)));
    }

    [Theory]
    [InlineData(null, 500)]
    [InlineData("", 500)]
    [InlineData("-3", 500)]
    [InlineData("abc", 500)]
    [InlineData("0", 0)]
    [InlineData("2000", 2000)]
    public void The_cap_is_configurable_with_a_safe_default(string? configured, int expected)
        => Assert.Equal(expected, OtpFakes.Cap(new InMemoryRateLimitService(), configured).Max);

    [Theory]
    [InlineData(null, 10)]
    [InlineData("", 10)]
    [InlineData("0", 10)]
    [InlineData("abc", 10)]
    [InlineData("60", 60)]
    public void The_address_limit_is_configurable_and_ten_by_default(string? configured, int expected)
        => Assert.Equal(expected, OtpFakes.Cap(new InMemoryRateLimitService(), ipMax: configured).IpMax);

    [Fact]
    public async Task A_configured_address_limit_is_the_one_applied()
    {
        var limiter = new InMemoryRateLimitService();
        var (otp, cap) = (new Otp(), OtpFakes.Cap(limiter, ipMax: "2"));
        Assert.Equal(200, await Send(limiter, otp, Phone(1), cap));
        Assert.Equal(200, await Send(limiter, otp, Phone(2), cap));
        Assert.Equal(429, await Send(limiter, otp, Phone(3), cap));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public async Task A_refusal_by_the_daily_cap_still_counts_against_the_address(string max)
    {
        var limiter = new InMemoryRateLimitService();
        var (otp, cap) = (new Otp(), OtpFakes.Cap(limiter, max));
        var uow = OtpFakes.Uow(by: phone => phone == Phone(99));
        for (var i = 0; i < OtpNewNumberCap.DefaultIpMax; i++) await Send(limiter, otp, Phone(i), cap, uow: uow);

        // The address is spent: even an existing account's number is now refused from it, so nothing can be probed.
        Assert.Equal(429, await Send(limiter, otp, Phone(99), cap, uow: uow));
        // The refused numbers kept their cooldown and phone permits.
        Assert.Equal(200, await Send(limiter, otp, Phone(99), cap, "198.51.100.1", uow));
        Assert.Equal(int.Parse(max) + 1, otp.Sent);
    }

    public static TheoryData<string> BadNumbers => new() { "9876543210\n", "9\u0668\u0667\u0666543210", "5876543210", "987654321" };

    [Theory]
    [MemberData(nameof(BadNumbers))]
    public void Only_ten_ascii_digits_are_a_phone_number(string phone)
    {
        Assert.False(new PhoneLoginSendOtpRequestValidator().Validate(new PhoneLoginSendOtpRequest { PhoneNumber = phone }).IsValid);
        Assert.False(new PhoneLoginVerifyOtpRequestValidator().Validate(new PhoneLoginVerifyOtpRequest { PhoneNumber = phone, Otp = "1234" }).IsValid);
        Assert.False(new PhoneOnboardingRequestValidator().Validate(new PhoneOnboardingRequest { PhoneNumber = phone, Name = "A", Gender = "Male", BirthMonth = 5, BirthYear = 1995 }).IsValid);
        Assert.False(new SendOtpRequestValidator().Validate(new SendOtpRequest { PhoneNumber = phone }).IsValid);
        Assert.False(new VerifyOtpRequestValidator().Validate(new VerifyOtpRequest { PhoneNumber = phone, Otp = "1234" }).IsValid);
        Assert.False(new VerifyPhoneRequestValidator().Validate(new VerifyPhoneRequest(phone, "1234")).IsValid);
    }

    [Theory]
    [InlineData("Male", true)]
    [InlineData("Female", true)]
    [InlineData("Other", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("male", false)]
    [InlineData("Robot", false)]
    public void Account_creation_requires_a_known_gender(string? gender, bool ok)
        => Assert.Equal(ok, new PhoneOnboardingRequestValidator()
            .Validate(new PhoneOnboardingRequest { PhoneNumber = "9876543210", Name = "A", Gender = gender, BirthMonth = 5, BirthYear = 1995 }).IsValid);

    // The mapped route itself: the minimal API must bind every parameter of the handler, or the API would not start.
    [Fact]
    public async Task The_mapped_send_route_binds_its_services_and_applies_the_address_limit()
    {
        var limiter = new InMemoryRateLimitService();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IRateLimitService>(limiter);
        builder.Services.AddSingleton<IOtpService>(new Otp());
        builder.Services.AddSingleton(OtpFakes.Uow());
        builder.Services.AddSingleton(OtpFakes.Cap(limiter, ipMax: "1"));
        builder.Services.AddValidatorsFromAssemblyContaining<PhoneLoginSendOtpRequestValidator>();
        await using var app = builder.Build();
        app.MapPost("/send", AuthHandlers.PhoneSendOtp);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).Single();

        async Task<int> Post(string phone)
        {
            using var scope = app.Services.CreateScope();
            var body = Encoding.UTF8.GetBytes($$"""{"phoneNumber":"{{phone}}"}""");
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, Response = { Body = new MemoryStream() } };
            http.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
            http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");
            http.Request.Method = "POST";
            http.Request.ContentType = "application/json";
            http.Request.ContentLength = body.Length;
            http.Request.Body = new MemoryStream(body);
            await endpoint.RequestDelegate!(http);
            return http.Response.StatusCode;
        }

        Assert.Equal(200, await Post(Phone(1)));
        Assert.Equal(429, await Post(Phone(2)));
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class Dead : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new HttpRequestException("down");
    }

    private sealed class Throws(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw ex;
    }

    [Fact]
    public async Task An_unreachable_whatsapp_is_a_failed_send_not_an_exception()
        => Assert.False(await SendThrough(new Dead()));

    // WhatsApp may already have the message: the limits must keep counting it.
    [Fact]
    public async Task A_timeout_or_a_lost_answer_counts_as_sent()
    {
        Assert.True(await SendThrough(new Throws(new TaskCanceledException())));
        Assert.True(await SendThrough(new Throws(new HttpRequestException(HttpRequestError.ResponseEnded))));
    }

    private static async Task<bool> SendThrough(HttpMessageHandler handler)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WhatsApp:PhoneNumberId"] = "1",
            ["WhatsApp:AccessToken"] = "test",
        }).Build();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var service = new WhatsAppOtpService(new HttpClient(handler), memory, NullLogger<WhatsAppOtpService>.Instance, configuration);

        return await service.SendOtpAsync("9876543210", "phone_login");
    }
}
