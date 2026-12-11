using System.Net;
using IPNetwork = System.Net.IPNetwork;

namespace RentNearBy.Api.Extensions;

// The domain is proxied by Cloudflare, so the one hop ProxyTrust believes is a Cloudflare edge address, not the user.
// Runs right after UseForwardedHeaders: only when that hop is inside Cloudflare's ranges is CF-Connecting-IP (which
// Cloudflare itself overwrites) taken as the client address. From any other address the header is ignored.
public static class CloudflareClientIp
{
    public const string ConfigKey = "Proxy:CloudflareNetworks";
    public const string Header = "CF-Connecting-IP";

    // https://www.cloudflare.com/ips-v4 and /ips-v6, read 2026-12-11. Proxy:CloudflareNetworks replaces the list.
    public static readonly string[] PublishedRanges =
    [
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18",
        "108.162.192.0/18", "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17",
        "162.158.0.0/15", "104.16.0.0/13", "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32",
        "2a06:98c0::/29", "2c0f:f248::/32",
    ];

    public static IReadOnlyList<IPNetwork> Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(ConfigKey);
        var values = section.GetChildren().Select(c => c.Value).Append(section.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .SelectMany(v => v!.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        return (values.Count > 0 ? values : (IEnumerable<string>)PublishedRanges)
            .Select(v => IPNetwork.TryParse(v, out var network) && network.PrefixLength > 0
                ? network
                : throw new InvalidOperationException($"{ConfigKey} holds a value that is not a CIDR network."))
            .ToList();
    }

    public static void Apply(HttpContext context, IReadOnlyList<IPNetwork> cloudflare)
    {
        if (context.Connection.RemoteIpAddress is not { } hop) return;
        if (hop.IsIPv4MappedToIPv6) hop = hop.MapToIPv4();
        if (!cloudflare.Any(n => n.Contains(hop))) return;
        var values = context.Request.Headers[Header];
        if (values.Count == 1 && IPAddress.TryParse(values[0], out var client))
            context.Connection.RemoteIpAddress = client;
    }

    public static IApplicationBuilder UseCloudflareClientIp(this IApplicationBuilder app, IConfiguration configuration)
    {
        var cloudflare = Read(configuration);
        return app.Use((context, next) =>
        {
            Apply(context, cloudflare);
            return next(context);
        });
    }
}
