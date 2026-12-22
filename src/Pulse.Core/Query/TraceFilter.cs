using Pulse.Core.Feedback;
using Pulse.Core.Ingest;

namespace Pulse.Core.Query;

/// <summary>
/// Which traces to list or total. Typed on purpose: request parameters (and so
/// Ask Pulse questions) produce one of these, and the query layer turns it into
/// parameterised SQL; no filter text ever becomes SQL.
/// </summary>
public sealed record TraceFilter
{
    public const int MaxTags = 10;

    public required TimeWindow Window { get; init; }

    public SpanStatus? Status { get; init; }

    /// <summary>Traces with at least one span from this provider (stored lowercase).</summary>
    public string? Provider { get; init; }

    /// <summary>Traces with at least one span of this model (exact).</summary>
    public string? Model { get; init; }

    /// <summary>Traces with a model call made with this prompt (exact; docs/decisions/0048).</summary>
    public string? PromptName { get; init; }

    /// <summary>With <see cref="PromptName"/>: only calls made with this version of it (exact).</summary>
    public string? PromptVersion { get; init; }

    /// <summary>Traces carrying all of these tags.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    public string? UserRef { get; init; }

    public string? SessionRef { get; init; }

    /// <summary>Case-insensitive substring of the trace name.</summary>
    public string? NameContains { get; init; }

    /// <summary>Traces that took at least this long, first span start to last span end.</summary>
    public TimeSpan? MinDuration { get; init; }

    /// <summary>Traces whose model calls cost at least this much in total.</summary>
    public decimal? MinCostUsd { get; init; }

    /// <summary>Traces a person rated (docs/decisions/0051).</summary>
    public FeedbackFilter? Feedback { get; init; }
}

/// <summary>
/// The order of a trace list. Only <see cref="Newest"/> has further pages; the
/// other orders return the top of the window (docs/decisions/0023).
/// </summary>
public enum TraceOrder
{
    /// <summary>By start time, newest first.</summary>
    Newest = 0,

    /// <summary>By duration, longest first.</summary>
    Slowest = 1,

    /// <summary>By total cost, highest first.</summary>
    Costliest = 2,
}
