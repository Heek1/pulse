using Pulse.Core.Ingest;

namespace Pulse.Core.Query;

/// <summary>
/// Which errors to list or total: those that happened in the window
/// (docs/decisions/0055). Typed, so that no request text ever becomes SQL.
/// </summary>
public sealed record ErrorFilter
{
    public required TimeWindow Window { get; init; }

    /// <summary>Only failures of this kind of step.</summary>
    public SpanKind? Kind { get; init; }

    /// <summary>Only failures of calls to this model, exactly.</summary>
    public string? Model { get; init; }

    /// <summary>Only the error with this fingerprint.</summary>
    public Guid? Fingerprint { get; init; }
}

/// <summary>The order of an error list; each returns the top of the window.</summary>
public enum ErrorOrder
{
    /// <summary>By how often it happened, most first.</summary>
    Frequent = 0,

    /// <summary>By when it first happened, newest first.</summary>
    Newest = 1,

    /// <summary>By when it last happened, newest first.</summary>
    Recent = 2,
}
