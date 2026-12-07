using Microsoft.Extensions.Configuration;

namespace Pulse.Hosting.Telemetry;

/// <summary>
/// Which of Pulse's own signals are exported, read from the standard
/// OpenTelemetry environment variables (docs/decisions/0034). Nothing is
/// exported unless an OTLP endpoint is configured.
/// </summary>
/// <param name="Traces">Export traces.</param>
/// <param name="Metrics">Export metrics.</param>
/// <param name="ServiceName">The <c>service.name</c> resource attribute.</param>
public sealed record TelemetrySettings(bool Traces, bool Metrics, string ServiceName)
{
    /// <summary>Whether any signal is exported.</summary>
    public bool Enabled => Traces || Metrics;

    /// <summary>
    /// Reads <c>OTEL_SDK_DISABLED</c>, <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> and its
    /// per-signal variants, <c>OTEL_TRACES_EXPORTER</c> and <c>OTEL_METRICS_EXPORTER</c>
    /// (only <c>none</c> changes anything), and <c>OTEL_SERVICE_NAME</c>.
    /// </summary>
    public static TelemetrySettings From(IConfiguration configuration, string defaultServiceName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultServiceName);

        var serviceName = configuration["OTEL_SERVICE_NAME"] is { } name && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : defaultServiceName;

        if (bool.TryParse(configuration["OTEL_SDK_DISABLED"]?.Trim(), out var disabled) && disabled)
        {
            return new TelemetrySettings(Traces: false, Metrics: false, serviceName);
        }

        var everySignal = HasValue(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var traces = (everySignal || HasValue(configuration["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"]))
            && !IsNone(configuration["OTEL_TRACES_EXPORTER"]);
        var metrics = (everySignal || HasValue(configuration["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"]))
            && !IsNone(configuration["OTEL_METRICS_EXPORTER"]);
        return new TelemetrySettings(traces, metrics, serviceName);
    }

    private static bool HasValue(string? value) => !string.IsNullOrWhiteSpace(value);

    private static bool IsNone(string? value) =>
        string.Equals(value?.Trim(), "none", StringComparison.OrdinalIgnoreCase);
}
