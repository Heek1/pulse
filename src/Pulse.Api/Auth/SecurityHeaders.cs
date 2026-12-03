using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Pulse.Api.Auth;

/// <summary>Response hardening and the public origin (decision 0015).</summary>
internal static class SecurityHeaders
{
    /// <summary>
    /// The API only ever returns JSON, so every response forbids rendering,
    /// framing, sniffing, caching and referrers; HSTS when the dashboard is https.
    /// </summary>
    public static IApplicationBuilder UsePulseSecurityHeaders(this IApplicationBuilder app)
    {
        var settings = app.ApplicationServices.GetRequiredService<IOptions<DashboardAuthOptions>>().Value;
        var https = settings.PublicUrl is { Scheme: "https" };
        return app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.XContentTypeOptions = "nosniff";
                headers.XFrameOptions = "DENY";
                headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                headers["Referrer-Policy"] = "no-referrer";
                if (!headers.ContainsKey(HeaderNames.CacheControl))
                {
                    headers.CacheControl = "no-store";
                }

                if (https)
                {
                    headers.StrictTransportSecurity = "max-age=31536000; includeSubDomains";
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
    }

    /// <summary>
    /// Requests under <c>/auth</c> see the configured public origin as their scheme
    /// and host, so the OAuth redirect URI never depends on request headers.
    /// </summary>
    public static IApplicationBuilder UsePulsePublicOrigin(this IApplicationBuilder app)
    {
        var settings = app.ApplicationServices.GetRequiredService<IOptions<DashboardAuthOptions>>().Value;
        if (settings.PublicUrl is not { } url)
        {
            return app;
        }

        var host = new HostString(url.Authority); // no port when it is the scheme's default
        return app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/auth", StringComparison.OrdinalIgnoreCase))
            {
                context.Request.Scheme = url.Scheme;
                context.Request.Host = host;
            }

            return next(context);
        });
    }
}
