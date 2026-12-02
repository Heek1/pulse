using Pulse.Core.Metrics;

namespace Pulse.Core.Ingest;

/// <summary>A span exactly as it was inserted (the database's RETURNING row).</summary>
public sealed record StoredSpan(
    Guid ProjectId,
    short RetentionDays,
    DateOnly Day,
    Guid TraceId,
    long SpanId,
    SpanKind Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    double DurationMs,
    SpanStatus Status,
    string? Provider,
    string? Model,
    int? InputTokens,
    int? OutputTokens,
    decimal? CostUsd);

/// <summary>Identifies a trace row (its partition columns included).</summary>
public sealed record TraceKey(Guid ProjectId, Guid TraceId, DateOnly Day, short RetentionDays);

/// <summary>What one batch adds to a trace row.</summary>
public sealed record TraceIncrement(
    TraceKey Key,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    SpanStatus Status,
    int SpanCount,
    int ErrorCount,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd);

/// <summary>Identifies a per-minute rollup row.</summary>
public sealed record RollupKey(Guid ProjectId, DateTimeOffset Bucket, string Provider, string Model);

/// <summary>What one batch adds to a per-minute rollup row.</summary>
public sealed record RollupIncrement(
    RollupKey Key,
    int Calls,
    int Errors,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    double DurationMsSum,
    IReadOnlyList<int> LatencyHistogram);

/// <summary>
/// Turns the spans a batch actually inserted into increments for the trace and
/// rollup rows. Fed only with inserted rows, it is what makes retries harmless:
/// a redelivered batch inserts nothing and therefore adds nothing.
/// </summary>
public static class IngestAggregator
{
    public static IReadOnlyList<TraceIncrement> Traces(IEnumerable<StoredSpan> inserted)
    {
        ArgumentNullException.ThrowIfNull(inserted);
        return
        [
            .. inserted
                .GroupBy(s => new TraceKey(s.ProjectId, s.TraceId, s.Day, s.RetentionDays))
                .Select(g => new TraceIncrement(
                    g.Key,
                    g.Min(s => s.StartedAt),
                    g.Max(s => s.EndedAt),
                    g.Any(s => s.Status == SpanStatus.Error) ? SpanStatus.Error : SpanStatus.Ok,
                    g.Count(),
                    g.Count(s => s.Status == SpanStatus.Error),
                    g.Sum(s => (long)(s.InputTokens ?? 0)),
                    g.Sum(s => (long)(s.OutputTokens ?? 0)),
                    g.Sum(s => s.CostUsd ?? 0))),
        ];
    }

    /// <summary>Per-minute rollups of model calls (LLM spans with a provider and model).</summary>
    public static IReadOnlyList<RollupIncrement> Rollups(IEnumerable<StoredSpan> inserted)
    {
        ArgumentNullException.ThrowIfNull(inserted);
        return
        [
            .. inserted
                .Where(s => s.Kind == SpanKind.Llm && s.Provider is not null && s.Model is not null)
                .GroupBy(s => new RollupKey(s.ProjectId, MinuteOf(s.StartedAt), s.Provider!, s.Model!))
                .Select(g => new RollupIncrement(
                    g.Key,
                    g.Count(),
                    g.Count(s => s.Status == SpanStatus.Error),
                    g.Sum(s => (long)(s.InputTokens ?? 0)),
                    g.Sum(s => (long)(s.OutputTokens ?? 0)),
                    g.Sum(s => s.CostUsd ?? 0),
                    g.Sum(s => s.DurationMs),
                    LatencyHistogram.Create(g.Select(s => s.DurationMs)))),
        ];
    }

    /// <summary>The UTC minute a span started in.</summary>
    public static DateTimeOffset MinuteOf(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero);
    }
}
