using Pulse.Core.Ingest;

namespace Pulse.Core.Query;

/// <summary>
/// Which traces to list. Typed on purpose: request parameters (and, later, Ask
/// Pulse) produce one of these, and the query layer turns it into parameterised
/// SQL; no filter text ever becomes SQL.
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

    /// <summary>Traces carrying all of these tags.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    public string? UserRef { get; init; }

    public string? SessionRef { get; init; }

    /// <summary>Case-insensitive substring of the trace name.</summary>
    public string? NameContains { get; init; }
}
