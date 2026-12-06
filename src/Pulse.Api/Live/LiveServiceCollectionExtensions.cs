using Microsoft.Extensions.Options;
using Pulse.Api.Auth;

namespace Pulse.Api.Live;

/// <summary>The live hub and its forwarder (decision 0027).</summary>
internal static class LiveServiceCollectionExtensions
{
    public static IServiceCollection AddPulseLive(this IServiceCollection services)
    {
        services.AddSignalR(options =>
        {
            // Clients only ever call Watch and Unwatch with a project id.
            options.MaximumReceiveMessageSize = 1024;
            options.MaximumParallelInvocationsPerClient = 1;
            options.StreamBufferCapacity = 1;
            options.EnableDetailedErrors = false;
        });
        services.AddSingleton<LiveConnections>();
        services.AddHostedService<LiveForwarder>();
        return services;
    }

    /// <summary>
    /// Refuses live connections that a browser opened from another site: a
    /// WebSocket handshake carries no CSRF token, so the hub checks where it came from.
    /// </summary>
    public static IApplicationBuilder UsePulseLiveOrigin(this IApplicationBuilder app)
    {
        var publicUrl = app.ApplicationServices.GetRequiredService<IOptions<DashboardAuthOptions>>().Value.PublicUrl;
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(LiveHub.Path, StringComparison.OrdinalIgnoreCase)
                && !IsFromDashboard(context.Request, publicUrl))
            {
                await DashboardProblems.WriteAsync(context, DashboardProblems.LiveCrossSite());
                return;
            }

            await next(context);
        });
    }

    public static IEndpointRouteBuilder MapPulseLive(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHub<LiveHub>(LiveHub.Path, options =>
        {
            options.ApplicationMaxBufferSize = 4 * 1024;
            options.TransportMaxBufferSize = 64 * 1024;
        });
        return endpoints;
    }

    /// <summary>
    /// A browser says where a request comes from; one from another site, or from
    /// an origin other than the dashboard's, is refused. Without an <c>Origin</c>
    /// the caller is not a browser and needs the session cookie itself.
    /// </summary>
    internal static bool IsFromDashboard(HttpRequest request, Uri? publicUrl)
    {
        if (request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin" or "none"))
        {
            return false;
        }

        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true;
        }

        return publicUrl is not null
            && Uri.TryCreate(origin, UriKind.Absolute, out var from)
            && Uri.Compare(from, publicUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }
}
