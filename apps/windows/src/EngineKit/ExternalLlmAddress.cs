using System.Net;

namespace SubtitleAdder.EngineKit;

/// <summary>
/// The engine's rule for where an API key may go (<c>translate.py</c>: <c>is_local_network_host</c>,
/// <c>api_key_transport_allowed</c>), so the app never sends a key the engine would refuse to send.
/// </summary>
public static class ExternalLlmAddress
{
    private static readonly IPNetwork[] LocalNetworks =
    [
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"), // carrier-grade NAT, used by Tailscale and similar overlays
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
    ];

    /// <summary>
    /// True for a host on this machine or the user's own network: loopback, private and link-local ranges,
    /// <c>localhost</c>, <c>.local</c> names and bare single-label names. Anything else counts as the internet.
    /// </summary>
    public static bool IsLocalNetworkHost(string? host)
    {
        var name = (host ?? "").Trim().Trim('[', ']').Split('%')[0].TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0) return false;
        // Also reads the legacy spellings the system resolver accepts ("127.1", "0x7f.1", "2130706433").
        if (IPAddress.TryParse(name, out var address))
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return LocalNetworks.Any(network => network.Contains(address));
        }
        if (name == "localhost" || name.EndsWith(".localhost", StringComparison.Ordinal) || name.EndsWith(".local", StringComparison.Ordinal))
            return true;
        return !name.Contains('.');
    }

    /// <summary>
    /// May an <c>Authorization: Bearer</c> key be sent to <paramref name="url"/>? Always over https; over http only to the
    /// local network.
    /// </summary>
    public static bool KeyTransportAllowed(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        // IdnHost is the name that is really looked up: "example。com" is example.com, not a single-label name.
        return uri.Scheme == Uri.UriSchemeHttp && IsLocalNetworkHost(uri.IdnHost);
    }

    /// <summary><paramref name="uri"/> with another host, without a trailing slash.</summary>
    public static string WithHost(Uri uri, string host) => new UriBuilder(uri) { Host = host }.Uri.ToString().TrimEnd('/');
}
