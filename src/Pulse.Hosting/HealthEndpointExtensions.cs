using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Pulse.Core.Diagnostics;

namespace Pulse.Hosting;

/// <summary>Maps the liveness and readiness endpoints.</summary>
public static class HealthEndpointExtensions
{
    /// <summary>Liveness: the process is up and can serve HTTP. Checks no dependencies.</summary>
    public const string LivenessPath = "/healthz";

    /// <summary>Readiness: every check tagged <see cref="HealthTags.Ready"/> passes.</summary>
    public const string ReadinessPath = "/readyz";

    /// <summary>
    /// Maps <c>/healthz</c> and <c>/readyz</c>. Both answer <c>200</c> when healthy
    /// and <c>503</c> when not, with a small JSON body and caching disabled.
    /// </summary>
    public static IEndpointRouteBuilder MapPulseHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapHealthChecks(LivenessPath, new HealthCheckOptions
        {
            Predicate = static _ => false,
            ResponseWriter = HealthResponseWriter.WriteAsync,
        });

        endpoints.MapHealthChecks(ReadinessPath, new HealthCheckOptions
        {
            Predicate = static registration => registration.Tags.Contains(HealthTags.Ready),
            ResponseWriter = HealthResponseWriter.WriteAsync,
        });

        return endpoints;
    }
}
