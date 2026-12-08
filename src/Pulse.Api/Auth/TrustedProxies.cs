using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Pulse.Api.Auth;

/// <summary>
/// The client's own address behind a reverse proxy (decision 0038). <c>X-Forwarded-For</c>
/// and <c>X-Forwarded-Proto</c> are believed only from the proxies the operator lists;
/// with none listed they are ignored, so a client cannot pick the address its limits count against.
/// </summary>
internal static class TrustedProxies
{
    /// <summary>Addresses and CIDR networks of the proxies in front of the API, separated by commas or spaces.</summary>
    public const string Setting = "Pulse:ForwardedHeaders:TrustedProxies";

    /// <summary>The middleware's options, or <c>null</c> when no proxy is listed.</summary>
    /// <exception cref="InvalidOperationException">An entry is neither an address nor a network.</exception>
    public static ForwardedHeadersOptions? Options(IConfiguration configuration)
    {
        var entries = (configuration[Setting] ?? "")
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            return null;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,

            // Walk back through every listed proxy and stop at the first address that is not one:
            // that is the client. Anything a client wrote further left is never reached.
            ForwardLimit = null,
        };

        // The defaults trust loopback; only what the operator lists is trusted.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var entry in entries)
        {
            if (entry.Contains('/'))
            {
                if (!System.Net.IPNetwork.TryParse(entry, out var network))
                {
                    throw Invalid(entry);
                }

                options.KnownIPNetworks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var address))
            {
                options.KnownProxies.Add(address);
            }
            else
            {
                throw Invalid(entry);
            }
        }

        return options;
    }

    /// <summary>Takes the client's address from the listed proxies' headers; does nothing when none is listed.</summary>
    public static IApplicationBuilder UsePulseTrustedProxies(this WebApplication app) =>
        Options(app.Configuration) is { } options ? app.UseForwardedHeaders(options) : app;

    private static InvalidOperationException Invalid(string entry) =>
        new($"{Setting}: \"{entry}\" is neither an IP address nor a network in CIDR notation, such as 10.0.0.0/8.");
}
