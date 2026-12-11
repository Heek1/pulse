using System.Diagnostics.Metrics;
using Pulse.Hosting.Telemetry;

namespace Pulse.Api.Ingest;

/// <summary>
/// Ingest instruments on the <c>Pulse</c> meter (docs/decisions/0034). Requests,
/// their status codes and durations come from ASP.NET Core's own metrics; these
/// count spans, which no request metric can.
/// </summary>
internal sealed class IngestMetrics
{
    public const string Pulse = "pulse";
    public const string Otlp = "otlp";
    public const string OtlpGrpc = "otlp_grpc";

    private readonly Counter<long> _accepted;
    private readonly Counter<long> _rejected;

    public IngestMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        var meter = meters.Create(PulseTelemetry.Name, PulseTelemetry.Version);
        _accepted = meter.CreateCounter<long>(
            "pulse.ingest.spans", "{span}", "Spans accepted and queued for storage.");
        _rejected = meter.CreateCounter<long>(
            "pulse.ingest.spans.rejected", "{span}", "Spans left out of an accepted OTLP request because they failed validation.");
    }

    /// <summary>Counts spans queued for storage.</summary>
    /// <param name="protocol"><see cref="Pulse"/> for <c>/v1/spans</c>, <see cref="Otlp"/> for <c>/v1/traces</c>, <see cref="OtlpGrpc"/> for OTLP over gRPC.</param>
    /// <param name="spans">How many.</param>
    public void Accepted(string protocol, int spans)
    {
        if (spans > 0)
        {
            _accepted.Add(spans, new KeyValuePair<string, object?>("pulse.ingest.protocol", protocol));
        }
    }

    /// <summary>Counts spans an OTLP request carried but Pulse did not keep (partial success).</summary>
    /// <param name="protocol"><see cref="Otlp"/> or <see cref="OtlpGrpc"/>.</param>
    /// <param name="spans">How many.</param>
    public void Rejected(string protocol, int spans)
    {
        if (spans > 0)
        {
            _rejected.Add(spans, new KeyValuePair<string, object?>("pulse.ingest.protocol", protocol));
        }
    }
}
