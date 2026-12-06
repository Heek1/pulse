using System.Net;
using System.Net.Sockets;

namespace Pulse.Core.Alerts;

/// <summary>
/// Which addresses a webhook may be sent to (docs/decisions/0028): public
/// unicast addresses only, plus any networks the operator lists in
/// <c>Pulse:Alerts:AllowedNetworks</c>. The check runs on every address a host
/// name resolves to, at the moment of connecting.
/// </summary>
public sealed class WebhookAddressPolicy
{
    /// <summary>IPv4 ranges that are not public: this network, private, shared, loopback, link-local (and the metadata services), protocol assignments, documentation, 6to4 relay, benchmarking, multicast and reserved.</summary>
    private static readonly IPNetwork[] BlockedV4 =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
    ];

    /// <summary>Global unicast IPv6; everything outside it (loopback, unique local, link-local, multicast…) is refused.</summary>
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    /// <summary>Inside global unicast, but not somewhere a webhook should go: protocol assignments (Teredo and others), documentation, 6to4, and SRv6 segment ids.</summary>
    private static readonly IPNetwork[] BlockedV6 =
    [
        IPNetwork.Parse("2001::/23"),
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("3fff::/20"),
    ];

    /// <summary>IPv4 addresses translated into IPv6 by NAT64, checked as the IPv4 address they carry.</summary>
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");

    private readonly IPNetwork[] _allowed;

    public WebhookAddressPolicy(IEnumerable<IPNetwork>? allowed = null)
    {
        _allowed = allowed?.ToArray() ?? [];
    }

    /// <summary>Public addresses only.</summary>
    public static WebhookAddressPolicy Default { get; } = new();

    /// <summary>The networks the operator allowed on top of public addresses.</summary>
    public IReadOnlyList<IPNetwork> Allowed => _allowed;

    /// <summary>
    /// Reads <c>Pulse:Alerts:AllowedNetworks</c>: CIDR blocks such as
    /// <c>10.20.0.0/16</c>. Throws <see cref="FormatException"/> on anything else.
    /// </summary>
    public static WebhookAddressPolicy FromNetworks(IEnumerable<string>? networks)
    {
        var parsed = new List<IPNetwork>();
        foreach (var network in networks ?? [])
        {
            if (string.IsNullOrWhiteSpace(network))
            {
                continue;
            }

            if (!IPNetwork.TryParse(network.Trim(), out var value))
            {
                throw new FormatException($"Pulse:Alerts:AllowedNetworks: '{network}' is not a CIDR block such as 10.20.0.0/16.");
            }

            parsed.Add(value);
        }

        return new WebhookAddressPolicy(parsed);
    }

    /// <summary>Whether a webhook may connect to this address.</summary>
    public bool IsAllowed(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var normalized = Normalize(address);
        foreach (var network in _allowed)
        {
            if (network.BaseAddress.AddressFamily == normalized.AddressFamily && network.Contains(normalized))
            {
                return true;
            }
        }

        return IsPublic(normalized);
    }

    /// <summary>Whether an address is public unicast, routable on the internet.</summary>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var normalized = Normalize(address);
        return normalized.AddressFamily switch
        {
            AddressFamily.InterNetwork => !BlockedV4.Any(n => n.Contains(normalized)),
            AddressFamily.InterNetworkV6 => normalized.ScopeId == 0
                && GlobalV6.Contains(normalized)
                && !BlockedV6.Any(n => n.Contains(normalized)),
            _ => false,
        };
    }

    /// <summary>An IPv4 address mapped (<c>::ffff:a.b.c.d</c>) or translated (<c>64:ff9b::a.b.c.d</c>) into IPv6, as IPv4.</summary>
    private static IPAddress Normalize(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && Nat64.Contains(address))
        {
            var bytes = address.GetAddressBytes();
            return new IPAddress(bytes.AsSpan(12, 4));
        }

        return address;
    }

    /// <summary>
    /// What is wrong with a webhook URL, or <see langword="null"/>: it must be an
    /// absolute https:// URL of at most 2,048 characters, without a user name,
    /// password or fragment, and an address in it must be allowed. Host names
    /// are checked when the webhook is sent, on the addresses they resolve to.
    /// </summary>
    public string? UrlProblem(string? value, out Uri? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return "A webhook URL is required.";
        }

        if (value.Length > MaxUrlLength)
        {
            return $"At most {MaxUrlLength} characters.";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            return "Not a URL, such as https://hooks.example.com/pulse.";
        }

        if (parsed.Scheme != Uri.UriSchemeHttps)
        {
            return "Webhooks are sent over https:// only.";
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            return "No user name or password in the URL; receivers check the signature instead.";
        }

        if (!string.IsNullOrEmpty(parsed.Fragment))
        {
            return "No #fragment: it is never sent.";
        }

        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            && IPAddress.TryParse(parsed.DnsSafeHost, out var literal)
            && !IsAllowed(literal))
        {
            return "That address is private, local or reserved; webhooks go to public addresses only.";
        }

        if (parsed.HostNameType == UriHostNameType.Dns && IsLocalName(parsed.DnsSafeHost) && _allowed.Length == 0)
        {
            return "That name is local to this machine; webhooks go to public addresses only.";
        }

        url = parsed;
        return null;
    }

    public const int MaxUrlLength = 2048;

    private static bool IsLocalName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
}
