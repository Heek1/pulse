using System.Text.Json;
using Pulse.Core.Ingest;

namespace Pulse.Core.Live;

/// <summary>A trace that just got new spans, as the live stream announces it (decision 0027).</summary>
/// <param name="TraceId">32 lowercase hex digits, as the query API writes trace ids.</param>
/// <param name="StartedAt">When the earliest of the new spans started.</param>
/// <param name="EndedAt">When the latest of the new spans ended.</param>
/// <param name="Spans">How many spans were stored.</param>
/// <param name="Errors">How many of them failed.</param>
public sealed record LiveTrace(string TraceId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, int Spans, int Errors);

/// <summary>
/// What the dashboards watching a project are told: the traces that got new
/// spans, newest first. It says only that something happened; the traces
/// themselves are read through the query API, which checks access every time.
/// </summary>
/// <param name="ProjectId">The project the traces belong to.</param>
/// <param name="Traces">At most <see cref="LiveUpdates.MaxTraces"/>, by the end of their newest span, newest first.</param>
/// <param name="More">Traces left out to keep the message small.</param>
public sealed record LiveUpdate(Guid ProjectId, IReadOnlyList<LiveTrace> Traces, int More);

/// <summary>Builds, merges and (de)serialises live updates.</summary>
public static class LiveUpdates
{
    /// <summary>Traces one update names at most; the rest are only counted.</summary>
    public const int MaxTraces = 100;

    /// <summary>The largest message accepted from the channel.</summary>
    public const int MaxMessageBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One update per project, from what a batch added to its traces.</summary>
    public static IReadOnlyList<LiveUpdate> From(IEnumerable<TraceIncrement> traces)
    {
        ArgumentNullException.ThrowIfNull(traces);
        return
        [
            .. traces
                .GroupBy(t => t.Key.ProjectId)
                .Select(g => Collect(
                    g.Key,
                    g.Select(t => new LiveTrace(TraceIds.FormatTraceId(t.Key.TraceId), t.StartedAt, t.EndedAt, t.SpanCount, t.ErrorCount)),
                    more: 0)),
        ];
    }

    /// <summary>Both updates of one project as one: a trace named in both is named once.</summary>
    public static LiveUpdate Merge(LiveUpdate earlier, LiveUpdate later)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        ArgumentNullException.ThrowIfNull(later);
        if (earlier.ProjectId != later.ProjectId)
        {
            throw new ArgumentException("Only updates of the same project can be merged.", nameof(later));
        }

        return Collect(earlier.ProjectId, earlier.Traces.Concat(later.Traces), Add(earlier.More, later.More));
    }

    public static byte[] Serialize(LiveUpdate update) => JsonSerializer.SerializeToUtf8Bytes(update, Json);

    /// <summary>Reads a message from the channel; anything malformed or out of range is refused.</summary>
    public static bool TryParse(ReadOnlySpan<byte> message, out LiveUpdate update)
    {
        update = null!;
        if (message.IsEmpty || message.Length > MaxMessageBytes)
        {
            return false;
        }

        LiveUpdate? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<LiveUpdate>(message, Json);
        }
        catch (JsonException)
        {
            return false;
        }

        if (parsed is not { Traces: { Count: <= MaxTraces } traces, More: >= 0 } || parsed.ProjectId == Guid.Empty || !traces.All(IsValid))
        {
            return false;
        }

        update = parsed;
        return true;
    }

    private static bool IsValid(LiveTrace? trace) =>
        trace is { Spans: > 0, Errors: >= 0 }
        && trace.Errors <= trace.Spans
        && trace.EndedAt >= trace.StartedAt
        && TraceIds.TryParseTraceId(trace.TraceId, out var id)
        && string.Equals(TraceIds.FormatTraceId(id), trace.TraceId, StringComparison.Ordinal);

    private static LiveUpdate Collect(Guid projectId, IEnumerable<LiveTrace> traces, int more)
    {
        var merged = traces
            .GroupBy(t => t.TraceId, StringComparer.Ordinal)
            .Select(g => new LiveTrace(
                g.Key,
                g.Min(t => t.StartedAt),
                g.Max(t => t.EndedAt),
                g.Aggregate(0, (sum, t) => Add(sum, t.Spans)),
                g.Aggregate(0, (sum, t) => Add(sum, t.Errors))))
            .OrderByDescending(t => t.EndedAt)
            .ThenBy(t => t.TraceId, StringComparer.Ordinal)
            .ToList();
        return new LiveUpdate(projectId, [.. merged.Take(MaxTraces)], Add(more, Math.Max(0, merged.Count - MaxTraces)));
    }

    // Counts only say "this much happened"; they stop at int.MaxValue instead of wrapping.
    private static int Add(int a, int b) => (int)Math.Min(int.MaxValue, (long)a + b);
}
