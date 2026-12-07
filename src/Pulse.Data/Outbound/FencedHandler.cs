using System.Net;
using System.Net.Sockets;
using Pulse.Core.Alerts;

namespace Pulse.Data.Outbound;

/// <summary>Why the fence refused a host.</summary>
public enum FenceRefusal
{
    /// <summary>The host name did not resolve.</summary>
    Dns,

    /// <summary>The host resolved to an address the policy refuses.</summary>
    BlockedAddress,
}

/// <summary>Thrown from the connect step when a host must not be reached.</summary>
public sealed class FenceRefusedException : Exception
{
    public FenceRefusedException(FenceRefusal refusal)
        : base(refusal == FenceRefusal.Dns ? "dns" : "blocked_address")
    {
        Refusal = refusal;
    }

    public FenceRefusedException()
        : this(FenceRefusal.BlockedAddress)
    {
    }

    public FenceRefusedException(string message)
        : base(message)
    {
    }

    public FenceRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public FenceRefusal Refusal { get; }
}

/// <summary>
/// The HTTP handler for calls a tenant starts: webhooks (docs/decisions/0028)
/// and Replay (docs/decisions/0035). The connection step resolves the host
/// itself, refuses it if any address is not allowed, and connects to an address
/// it checked, so a second DNS answer cannot swap it. No proxy, no redirects,
/// no cookies.
/// </summary>
public static class FencedHandler
{
    public static SocketsHttpHandler Create(
        WebhookAddressPolicy policy,
        TimeSpan connectTimeout,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var lookup = resolve ?? ResolveAsync;
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = connectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = (context, cancellationToken) => ConnectAsync(policy, lookup, context.DnsEndPoint, cancellationToken),
        };
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        await Dns.GetHostAddressesAsync(host, cancellationToken);

    internal static async ValueTask<Stream> ConnectAsync(
        WebhookAddressPolicy policy,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        DnsEndPoint endpoint,
        CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await resolve(endpoint.Host, cancellationToken);
            }
            catch (SocketException)
            {
                throw new FenceRefusedException(FenceRefusal.Dns);
            }
        }

        if (addresses.Length == 0)
        {
            throw new FenceRefusedException(FenceRefusal.Dns);
        }

        // One refused address refuses the host: a name cannot mix a public address with an internal one.
        if (addresses.Any(address => !policy.IsAllowed(address)))
        {
            throw new FenceRefusedException(FenceRefusal.BlockedAddress);
        }

        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }
}
