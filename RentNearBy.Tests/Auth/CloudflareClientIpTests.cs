using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Extensions;

namespace RentNearBy.Tests.Auth;

public class CloudflareClientIpTests
{
    private const string Edge = "162.158.10.20";

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    // The real order of Program.cs: forwarded headers (one trusted hop), then the Cloudflare step.
    private static async Task<string> RemoteAfterAsync(string peer, string? forwardedFor, string[] cfHeader, IConfiguration? configuration = null)
    {
        var config = configuration ?? Config((ProxyTrust.ConfigKey, "10.0.0.0/8"));
        var options = new ForwardedHeadersOptions();
        ProxyTrust.Apply(options, config);
        var seen = "";
        var cloudflare = CloudflareClientIp.Read(config);
        RequestDelegate last = ctx =>
        {
            CloudflareClientIp.Apply(ctx, cloudflare);
            seen = ctx.Connection.RemoteIpAddress!.ToString();
            return Task.CompletedTask;
        };
        var middleware = new ForwardedHeadersMiddleware(last, NullLoggerFactory.Instance, Options.Create(options));
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwardedFor is not null) http.Request.Headers["X-Forwarded-For"] = forwardedFor;
        if (cfHeader.Length > 0) http.Request.Headers[CloudflareClientIp.Header] = cfHeader;
        await middleware.Invoke(http);
        return seen;
    }

    [Theory]
    [InlineData(Edge, "49.36.1.2")]
    [InlineData("2606:4700:10::1", "2409:4050:1:2::7")]
    [InlineData("::ffff:162.158.10.20", "49.36.1.2")]
    public async Task Behind_cloudflare_the_header_is_the_client(string edge, string client)
        => Assert.Equal(client, await RemoteAfterAsync("10.0.1.5", edge, [client]));

    [Fact]
    public async Task A_forged_header_from_a_non_cloudflare_client_is_ignored()
        => Assert.Equal("203.0.113.9", await RemoteAfterAsync("10.0.1.5", "203.0.113.9", ["1.2.3.4"]));

    [Fact]
    public async Task A_forged_forwarded_for_naming_cloudflare_does_not_unlock_the_header()
        // The client wrote the Cloudflare entry; the trusted proxy appended the real peer, and only that is believed.
        => Assert.Equal("203.0.113.9", await RemoteAfterAsync("10.0.1.5", $"{Edge}, 203.0.113.9", ["1.2.3.4"]));

    [Fact]
    public async Task A_direct_caller_cannot_forge_either_header()
        => Assert.Equal("203.0.113.9", await RemoteAfterAsync("203.0.113.9", Edge, ["1.2.3.4"]));

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("")]
    [InlineData("49.36.1.2, 1.2.3.4")]
    public async Task A_broken_header_keeps_the_edge_address(string header)
        => Assert.Equal(Edge, await RemoteAfterAsync("10.0.1.5", Edge, [header]));

    [Fact]
    public async Task A_repeated_header_is_not_believed()
        => Assert.Equal(Edge, await RemoteAfterAsync("10.0.1.5", Edge, ["49.36.1.2", "1.2.3.4"]));

    [Fact]
    public async Task The_list_can_be_replaced_by_configuration()
    {
        var config = Config((ProxyTrust.ConfigKey, "10.0.0.0/8"), (CloudflareClientIp.ConfigKey, "198.51.100.0/24"));
        Assert.Equal("49.36.1.2", await RemoteAfterAsync("10.0.1.5", "198.51.100.7", ["49.36.1.2"], config));
        Assert.Equal(Edge, await RemoteAfterAsync("10.0.1.5", Edge, ["49.36.1.2"], config));
    }

    [Fact]
    public void The_default_is_the_published_list_and_a_blank_value_keeps_it()
    {
        Assert.Equal(22, CloudflareClientIp.Read(Config()).Count);
        Assert.Equal(22, CloudflareClientIp.Read(Config((CloudflareClientIp.ConfigKey, ""))).Count);
    }

    [Theory]
    [InlineData("not-a-network")]
    [InlineData("0.0.0.0/0")]
    public void A_bad_or_open_entry_stops_the_start(string value)
        => Assert.Throws<InvalidOperationException>(() => CloudflareClientIp.Read(Config((CloudflareClientIp.ConfigKey, value))));

    [Fact]
    public void Program_runs_the_step_right_after_the_forwarded_headers()
    {
        var program = TaxiSourceFile("RentNearBy.Api", "Program.cs").Replace("\r\n", "\n");
        Assert.Contains("app.UseForwardedHeaders();\napp.UseCloudflareClientIp(app.Configuration);\n", program);
    }

    private static string TaxiSourceFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }
}
