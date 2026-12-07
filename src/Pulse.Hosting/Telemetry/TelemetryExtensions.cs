using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Pulse.Hosting.Telemetry;

/// <summary>
/// Pulse observing itself: traces and metrics of the API and the worker over
/// OTLP, to any OpenTelemetry backend or to a Pulse project (docs/decisions/0034).
/// Logs stay structured JSON on standard output and carry the trace and span ids.
/// </summary>
public static class TelemetryExtensions
{
    // Meters that .NET, ASP.NET Core and Npgsql publish on their own.
    private static readonly string[] Meters =
    [
        PulseTelemetry.Name,
        "Microsoft.AspNetCore.Hosting",
        "Microsoft.AspNetCore.Server.Kestrel",
        "System.Net.Http",
        "System.Runtime",
        "Npgsql",
    ];

    /// <summary>
    /// Exports traces and metrics when an OTLP endpoint is configured with the
    /// standard <c>OTEL_*</c> variables; does nothing otherwise.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceName">The default <c>service.name</c>, such as <c>pulse-api</c>.</param>
    public static TBuilder AddPulseTelemetry<TBuilder>(this TBuilder builder, string serviceName)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        var settings = TelemetrySettings.From(builder.Configuration, serviceName);
        if (!settings.Enabled)
        {
            return builder;
        }

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(settings.ServiceName, serviceVersion: PulseTelemetry.Version));

        if (settings.Traces)
        {
            telemetry.WithTracing(tracing => tracing
                .ConfigureSampler(static (_, sampler) => new DetachedClientSpanSampler(sampler))
                .AddSource(PulseTelemetry.Name, "Npgsql", "System.Net.Http")
                .AddAspNetCoreInstrumentation(static options => options.Filter = ShouldTrace)
                .AddOtlpExporter(static options => options.UserAgentProductIdentifier = PulseTelemetry.ExporterUserAgent));
        }

        if (settings.Metrics)
        {
            telemetry.WithMetrics(static metrics => metrics
                .AddMeter(Meters)
                .AddOtlpExporter(static options => options.UserAgentProductIdentifier = PulseTelemetry.ExporterUserAgent));
        }

        return builder;
    }

    /// <summary>
    /// Requests worth a trace: everything except the container health probes,
    /// which run every few seconds, and Pulse's own exporter sending spans.
    /// </summary>
    internal static bool ShouldTrace(HttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments(HealthEndpointExtensions.LivenessPath, StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments(HealthEndpointExtensions.ReadinessPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var agent = context.Request.Headers.UserAgent.ToString();
        return !agent.StartsWith(PulseTelemetry.ExporterUserAgent, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Drops client spans that start a trace (a database command or an HTTP call
/// with nothing around it) and leaves every other decision to the sampler the
/// SDK chose, <c>OTEL_TRACES_SAMPLER</c> included.
/// </summary>
/// <remarks>
/// The worker stores ingested spans outside any traced operation. Were its
/// database commands traced, a Pulse sending its telemetry to itself would
/// store spans about storing spans for as long as it runs.
/// </remarks>
internal sealed class DetachedClientSpanSampler(Sampler inner) : Sampler
{
    private static readonly SamplingResult Drop = new(SamplingDecision.Drop);

    public override SamplingResult ShouldSample(in SamplingParameters samplingParameters) =>
        samplingParameters.Kind == ActivityKind.Client && samplingParameters.ParentContext.TraceId == default
            ? Drop
            : inner.ShouldSample(samplingParameters);
}
