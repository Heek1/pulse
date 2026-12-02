using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Pulse.Hosting;

/// <summary>Defaults every Pulse process starts with.</summary>
public static class ServiceDefaultsExtensions
{
    /// <summary>
    /// Hides the server banner, switches to structured JSON logs outside
    /// development, and registers the health-check service.
    /// </summary>
    public static WebApplicationBuilder AddPulseServiceDefaults(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Do not advertise the server implementation to clients.
        builder.WebHost.ConfigureKestrel(static options => options.AddServerHeader = false);

        builder.AddPulseLogging();
        builder.Services.AddHealthChecks();
        return builder;
    }

    /// <summary>
    /// Structured JSON console logs outside development; the default console
    /// format in development. Used by web hosts and one-shot commands alike.
    /// </summary>
    public static TBuilder AddPulseLogging<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!builder.Environment.IsDevelopment())
        {
            // One JSON object per line, UTC timestamps: what container log collectors expect.
            builder.Logging.ClearProviders();
            builder.Logging.AddJsonConsole(static options =>
            {
                options.UseUtcTimestamp = true;
                options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
                options.IncludeScopes = true;
            });
        }

        return builder;
    }
}
