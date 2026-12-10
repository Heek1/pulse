using System.Diagnostics.Metrics;
using Pulse.Data.Ingest;
using Pulse.Hosting.Telemetry;

namespace Pulse.Worker;

/// <summary>
/// Storage instruments on the <c>Pulse</c> meter (docs/decisions/0034). The
/// worker records no spans while it stores spans: a Pulse that observes itself
/// would otherwise store spans about storing spans for as long as it runs.
/// </summary>
internal sealed class WorkerMetrics
{
    private readonly Counter<long> _spans;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _deadLetters;

    public WorkerMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        var meter = meters.Create(PulseTelemetry.Name, PulseTelemetry.Version);
        _spans = meter.CreateCounter<long>(
            "pulse.worker.spans", "{span}", "Spans read from the ingest stream, by outcome: stored, duplicate or expired.");
        _duration = meter.CreateHistogram<double>(
            "pulse.worker.batch.duration", "s", "Time to store one batch of stream entries in PostgreSQL.");
        _deadLetters = meter.CreateCounter<long>(
            "pulse.worker.dead_letters", "{entry}", "Stream entries the worker could not store, by outcome: stored, over_limit or no_project.");
    }

    /// <summary>Records one successful write.</summary>
    public void Stored(SpanWriteResult result, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(result);
        Add(result.Inserted, "stored");
        Add(result.Received - result.Inserted - result.Expired, "duplicate");
        Add(result.Expired, "expired");
        _duration.Record(elapsed.TotalSeconds);
    }

    /// <summary>Records an entry the worker gave up on, and whether it was kept (decision 0041).</summary>
    public void DeadLettered(DeadLetterOutcome outcome)
    {
        var name = outcome switch
        {
            DeadLetterOutcome.Stored => "stored",
            DeadLetterOutcome.OverLimit => "over_limit",
            DeadLetterOutcome.NoProject => "no_project",
            _ => null, // already counted when it was first moved
        };
        if (name is not null)
        {
            _deadLetters.Add(1, new KeyValuePair<string, object?>("pulse.outcome", name));
        }
    }

    private void Add(int spans, string outcome)
    {
        if (spans > 0)
        {
            _spans.Add(spans, new KeyValuePair<string, object?>("pulse.outcome", outcome));
        }
    }
}
