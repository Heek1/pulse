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
    decimal? CostUsd,
    string Name = "",
    IReadOnlyDictionary<string, int>? Masked = null,
    int? CacheReadTokens = null,
    int? CacheWriteTokens = null,
    decimal? CacheSavedUsd = null,
    string? PromptName = null,
    string? PromptVersion = null,
    double? FirstTokenMs = null);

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

/// <summary>
/// What one batch adds to a per-minute rollup row. The first-token histogram
/// counts only the calls that streamed, and is empty when none did (docs/decisions/0054).
/// </summary>
public sealed record RollupIncrement(
    RollupKey Key,
    int Calls,
    int Errors,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    double DurationMsSum,
    IReadOnlyList<int> LatencyHistogram,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0,
    decimal CacheSavedUsd = 0,
    IReadOnlyList<int>? FirstTokenHistogram = null);

/// <summary>Identifies an hourly Privacy Shield rollup row: one kind of masked value in spans of one name.</summary>
public sealed record PrivacyKey(Guid ProjectId, DateTimeOffset Bucket, string Kind, string SpanName);

/// <summary>What one batch adds to an hourly Privacy Shield rollup row.</summary>
/// <param name="Key">The row: project, hour, kind and span name.</param>
/// <param name="Masked">Values of the kind the SDK replaced.</param>
/// <param name="Spans">Spans in which it replaced at least one.</param>
public sealed record PrivacyIncrement(PrivacyKey Key, long Masked, int Spans);

/// <summary>
/// Identifies an hourly prompt rollup row (docs/decisions/0048). A prompt without a
/// version, and a call without a model, are keyed by an empty string.
/// </summary>
public sealed record PromptKey(Guid ProjectId, DateTimeOffset Bucket, string Name, string Version, string Model);

/// <summary>What one batch adds to an hourly prompt rollup row.</summary>
/// <param name="Key">The row: project, hour, prompt, version and model.</param>
/// <param name="Calls">Model calls made with the prompt.</param>
/// <param name="PricedCalls">Of those, the calls that had a price, so cost per call leaves out the rest.</param>
/// <param name="Errors">Calls that failed.</param>
/// <param name="InputTokens">Input tokens of the calls.</param>
/// <param name="OutputTokens">Output tokens of the calls.</param>
/// <param name="CostUsd">Cost of the priced calls.</param>
/// <param name="DurationMsSum">Total duration of the calls.</param>
/// <param name="LatencyHistogram">The calls' durations in the buckets of <see cref="Metrics.LatencyHistogram"/>.</param>
public sealed record PromptIncrement(
    PromptKey Key,
    int Calls,
    int PricedCalls,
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
                    LatencyHistogram.Create(g.Select(s => s.DurationMs)),
                    g.Sum(s => (long)(s.CacheReadTokens ?? 0)),
                    g.Sum(s => (long)(s.CacheWriteTokens ?? 0)),
                    g.Sum(s => s.CacheSavedUsd ?? 0),
                    g.Any(s => s.FirstTokenMs is not null)
                        ? LatencyHistogram.Create(g.Where(s => s.FirstTokenMs is not null).Select(s => s.FirstTokenMs!.Value))
                        : [])),
        ];
    }

    /// <summary>
    /// Hourly counts of what the SDK's Privacy Shield masked, by kind and span name
    /// (docs/decisions/0025). Only the counts the span carries are used; values never reach Pulse.
    /// </summary>
    public static IReadOnlyList<PrivacyIncrement> Privacy(IEnumerable<StoredSpan> inserted)
    {
        ArgumentNullException.ThrowIfNull(inserted);
        return
        [
            .. inserted
                .Where(s => s.Masked is { Count: > 0 })
                .SelectMany(s => s.Masked!.Select(m => (Key: new PrivacyKey(s.ProjectId, HourOf(s.StartedAt), m.Key, s.Name), Count: m.Value)))
                .GroupBy(m => m.Key)
                .Select(g => new PrivacyIncrement(g.Key, g.Sum(m => (long)m.Count), g.Count())),
        ];
    }

    /// <summary>
    /// Hourly rollups of model calls made with a prompt, by its version and the
    /// model (docs/decisions/0048). Other spans that name a prompt are not counted.
    /// </summary>
    public static IReadOnlyList<PromptIncrement> Prompts(IEnumerable<StoredSpan> inserted)
    {
        ArgumentNullException.ThrowIfNull(inserted);
        return
        [
            .. inserted
                .Where(s => s.Kind == SpanKind.Llm && s.PromptName is not null)
                .GroupBy(s => new PromptKey(s.ProjectId, HourOf(s.StartedAt), s.PromptName!, s.PromptVersion ?? "", s.Model ?? ""))
                .Select(g => new PromptIncrement(
                    g.Key,
                    g.Count(),
                    g.Count(s => s.CostUsd is not null),
                    g.Count(s => s.Status == SpanStatus.Error),
                    g.Sum(s => (long)(s.InputTokens ?? 0)),
                    g.Sum(s => (long)(s.OutputTokens ?? 0)),
                    g.Sum(s => s.CostUsd ?? 0),
                    g.Sum(s => s.DurationMs),
                    LatencyHistogram.Create(g.Select(s => s.DurationMs)))),
        ];
    }

    /// <summary>The UTC hour a span started in.</summary>
    public static DateTimeOffset HourOf(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    /// <summary>The UTC minute a span started in.</summary>
    public static DateTimeOffset MinuteOf(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero);
    }
}
