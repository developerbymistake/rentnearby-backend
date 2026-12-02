using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Middleware;

namespace RentNearBy.Tests.Outings.Edge;

// T10 / R-S26: X-Forwarded-For is believed only from Proxy:TrustedNetworks and only for one hop; Production refuses
// to start with an empty list; the container publishes no host port.
public class ForwardedHeaderTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private static async Task<string?> RemoteAfterAsync(IConfiguration config, string peer, string forwardedFor)
    {
        var options = new ForwardedHeadersOptions();
        ProxyTrust.Apply(options, config);
        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options));
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        http.Request.Headers["X-Forwarded-For"] = forwardedFor;
        await middleware.Invoke(http);
        return http.Connection.RemoteIpAddress?.ToString();
    }

    [Fact]
    public async Task Untrusted_hop_xff_is_ignored()
    {
        var config = Config((ProxyTrust.ConfigKey, "10.0.0.0/8"));
        Assert.Equal("198.51.100.7", await RemoteAfterAsync(config, "198.51.100.7", "1.2.3.4"));
    }

    [Fact]
    public async Task The_trusted_proxy_hands_over_the_client_address()
    {
        var config = Config((ProxyTrust.ConfigKey, "10.0.0.0/8"));
        Assert.Equal("203.0.113.9", await RemoteAfterAsync(config, "10.0.1.5", "203.0.113.9"));
    }

    [Fact]
    public async Task Only_one_hop_is_believed_so_a_forged_first_entry_changes_nothing()
    {
        var config = Config((ProxyTrust.ConfigKey, "10.0.0.0/8"));
        // The client sent "1.2.3.4"; the proxy appended the real peer. Only the last entry is taken.
        Assert.Equal("203.0.113.9", await RemoteAfterAsync(config, "10.0.1.5", "1.2.3.4, 203.0.113.9"));
    }

    [Fact]
    public async Task With_no_list_only_loopback_is_believed()
    {
        Assert.Equal("10.0.1.5", await RemoteAfterAsync(Config(), "10.0.1.5", "203.0.113.9"));
    }

    [Fact]
    public void The_list_reads_the_array_form_and_the_comma_form_with_single_addresses()
    {
        var options = new ForwardedHeadersOptions();
        ProxyTrust.Apply(options, Config(("Proxy:TrustedNetworks:0", "10.0.0.0/8"), ("Proxy:TrustedNetworks:1", "172.16.0.0/12, 192.168.1.10")));

        Assert.Equal(1, options.ForwardLimit);
        Assert.Equal(2, options.KnownNetworks.Count);
        Assert.Equal([IPAddress.Parse("192.168.1.10")], options.KnownProxies);
        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/99")]
    [InlineData("10.0.0.0/0")]
    public void A_bad_or_open_entry_stops_the_start(string value)
        => Assert.Throws<InvalidOperationException>(() => ProxyTrust.Apply(new ForwardedHeadersOptions(), Config((ProxyTrust.ConfigKey, value))));

    [Fact]
    public void Production_refuses_to_start_with_an_empty_list()
    {
        Assert.Throws<InvalidOperationException>(() => ProxyTrust.RequireInProduction(new Env(Environments.Production), Config()));
        Assert.Throws<InvalidOperationException>(() => ProxyTrust.RequireInProduction(new Env(Environments.Production), Config((ProxyTrust.ConfigKey, "  "))));
        ProxyTrust.RequireInProduction(new Env(Environments.Production), Config((ProxyTrust.ConfigKey, "10.0.0.0/8")));
        ProxyTrust.RequireInProduction(new Env(Environments.Development), Config());
    }

    [Fact]
    public void Program_wires_the_trust_and_the_compose_file_publishes_no_port()
    {
        var program = EdgeSources.Read("RentNearBy.Api", "Program.cs");
        Assert.Contains("ProxyTrust.RequireInProduction(builder.Environment, builder.Configuration);", program);
        Assert.Contains("ProxyTrust.Apply(options, builder.Configuration)", program);
        Assert.DoesNotContain("KnownNetworks.Clear()", program);
        Assert.True(program.IndexOf("app.UseForwardedHeaders();", StringComparison.Ordinal) < program.IndexOf("app.UseEdge();", StringComparison.Ordinal));
        Assert.True(program.IndexOf("app.UseEdge();", StringComparison.Ordinal) < program.IndexOf("app.UseAuthentication();", StringComparison.Ordinal));

        var compose = EdgeSources.Read("docker-compose.yml");
        Assert.DoesNotContain("ports:", compose);
        Assert.DoesNotContain("5000:5000", compose);
        Assert.Contains("Proxy__TrustedNetworks:", compose);
        Assert.Contains("Outings__PlaceRefKey:", compose);
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}

// T14: JSON bodies of the traveller routes are capped at 16 KB before they are read; photo uploads keep their own cap.
public class BodyLimitTests
{
    private static DefaultHttpContext Request(string method, string path, string contentType, long? length)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.ContentType = contentType;
        http.Request.ContentLength = length;
        http.Response.Body = new MemoryStream();
        return http;
    }

    [Theory]
    [InlineData("POST", "/api/v1/trips", true)]
    [InlineData("PUT", "/api/v1/trips/3f2b8c1e-6a7d-4e0f-9b1c-2d3e4f5a6b7c/places", true)]
    [InlineData("POST", "/api/v1/friends/requests", true)]
    [InlineData("POST", "/api/v1/social/feedback", true)]
    [InlineData("POST", "/api/v1/admin-auth/login", true)]
    [InlineData("GET", "/api/v1/trips/feed", false)]
    [InlineData("POST", "/api/v1/stays/me/photos", false)]
    [InlineData("POST", "/api/v1/tripsy", false)]
    public void The_cap_covers_the_json_write_routes_of_the_feature(string method, string path, bool applies)
        => Assert.Equal(applies, JsonBodyLimitMiddleware.Applies(Request(method, path, "application/json", 10).Request));

    [Fact]
    public void A_multipart_upload_is_not_capped_here()
        => Assert.False(JsonBodyLimitMiddleware.Applies(Request("POST", "/api/v1/social/me/photo", "multipart/form-data; boundary=x", 5_000_000).Request));

    [Fact]
    public async Task A_declared_body_over_16_kb_is_answered_413_and_never_reaches_the_handler()
    {
        var reached = false;
        var middleware = new JsonBodyLimitMiddleware(_ => { reached = true; return Task.CompletedTask; });
        var http = Request("POST", "/api/v1/trips", "application/json", JsonBodyLimitMiddleware.MaxBytes + 1);

        await middleware.InvokeAsync(http);

        Assert.Equal(413, http.Response.StatusCode);
        Assert.False(reached);
        http.Response.Body.Position = 0;
        Assert.Contains("\"PayloadTooLarge\"", await new StreamReader(http.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_body_of_16_kb_passes_and_the_reader_limit_is_set_for_a_chunked_body()
    {
        var feature = new SizeFeature();
        var middleware = new JsonBodyLimitMiddleware(_ => Task.CompletedTask);
        var http = Request("POST", "/api/v1/trips", "application/json", null);
        http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(feature);

        await middleware.InvokeAsync(http);

        Assert.Equal(JsonBodyLimitMiddleware.MaxBytes, feature.MaxRequestBodySize);
        Assert.Equal(16 * 1024, JsonBodyLimitMiddleware.MaxBytes);
    }

    [Fact]
    public async Task A_lock_timeout_is_answered_429_with_retry_after_2_and_never_500()
    {
        var metrics = new RentNearBy.Infrastructure.Services.EdgeMetrics();
        var timeout = new Npgsql.PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.LockNotAvailable);
        var middleware = new LockTimeoutMiddleware(_ => throw new Microsoft.EntityFrameworkCore.DbUpdateException("save failed", timeout),
            NullLogger<LockTimeoutMiddleware>.Instance, metrics);
        var http = Request("POST", "/api/v1/trips", "application/json", 10);

        await middleware.InvokeAsync(http);

        Assert.Equal(429, http.Response.StatusCode);
        Assert.Equal("2", http.Response.Headers.RetryAfter.ToString());
        Assert.Equal(1, metrics.LockTimeoutTotal);
        http.Response.Body.Position = 0;
        Assert.Contains("\"TooManyRequests\"", await new StreamReader(http.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Another_database_error_is_not_swallowed()
    {
        var unique = new Npgsql.PostgresException("duplicate", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.UniqueViolation);
        var middleware = new LockTimeoutMiddleware(_ => throw unique, NullLogger<LockTimeoutMiddleware>.Instance, new RentNearBy.Infrastructure.Services.EdgeMetrics());

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => middleware.InvokeAsync(Request("POST", "/api/v1/trips", "application/json", 10)));
        Assert.False(LockTimeoutMiddleware.IsLockTimeout(new InvalidOperationException("bug")));
    }

    private sealed class SizeFeature : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }
    }
}
