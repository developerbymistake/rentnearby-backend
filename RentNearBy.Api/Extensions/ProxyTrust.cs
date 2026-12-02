using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace RentNearBy.Api.Extensions;

// X-Forwarded-For is believed only from the proxy networks named in Proxy:TrustedNetworks (the Docker network Traefik
// reaches this container on), and only its last hop (ForwardLimit 1). Every per-IP limit stands on this: with an
// open list a caller could forge his address. Production refuses to start with an empty list.
public static class ProxyTrust
{
    public const string ConfigKey = "Proxy:TrustedNetworks";

    // Accepts the array form (Proxy:TrustedNetworks:0, :1) and one comma or space separated value; CIDR or single address.
    public static IReadOnlyList<string> Read(IConfiguration configuration)
    {
        var values = new List<string>();
        var section = configuration.GetSection(ConfigKey);
        if (!string.IsNullOrWhiteSpace(section.Value)) values.Add(section.Value);
        foreach (var child in section.GetChildren())
            if (!string.IsNullOrWhiteSpace(child.Value)) values.Add(child.Value);
        return values
            .SelectMany(v => v.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool TryParse(string value, out IPNetwork? network, out IPAddress? address)
    {
        network = null;
        address = null;
        var slash = value.IndexOf('/');
        if (slash < 0) return IPAddress.TryParse(value, out address);
        if (!IPAddress.TryParse(value.AsSpan(0, slash), out var prefix)) return false;
        if (!int.TryParse(value.AsSpan(slash + 1), out var length)) return false;
        var max = prefix.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        if (length < 1 || length > max) return false;
        network = new IPNetwork(prefix, length);
        return true;
    }

    public static void Apply(ForwardedHeadersOptions options, IConfiguration configuration)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        var entries = Read(configuration);
        // No entry: the framework default stays (loopback only), so a header from any other caller is ignored.
        if (entries.Count == 0) return;
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var entry in entries)
        {
            if (!TryParse(entry, out var network, out var address))
                throw new InvalidOperationException($"{ConfigKey} holds a value that is not an address or a CIDR network.");
            if (network is not null) options.KnownNetworks.Add(network);
            else options.KnownProxies.Add(address!);
        }
    }

    public static void RequireInProduction(IHostEnvironment environment, IConfiguration configuration)
    {
        if (environment.IsProduction() && Read(configuration).Count == 0)
            throw new InvalidOperationException(
                $"{ConfigKey} is empty. Set it to the proxy network (for example 10.0.0.0/8 or the Docker network of Traefik) before starting in Production.");
    }
}
