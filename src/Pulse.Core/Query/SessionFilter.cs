using Pulse.Core.Ingest;

namespace Pulse.Core.Query;

/// <summary>
/// Which sessions to list or total: those with a trace that started in the window
/// (docs/decisions/0049). Like <see cref="TraceFilter"/>, it is typed so that no
/// request text ever becomes SQL.
/// </summary>
public sealed record SessionFilter
{
    public required TimeWindow Window { get; init; }

    /// <summary><see cref="SpanStatus.Error"/>: with a failed trace in the window; <see cref="SpanStatus.Ok"/>: without one.</summary>
    public SpanStatus? Status { get; init; }

    /// <summary>Only this user's traces, and so only the sessions they are part of.</summary>
    public string? UserRef { get; init; }
}

/// <summary>
/// The order of a session list. Only <see cref="Recent"/> has further pages; the
/// other orders return the top of the window.
/// </summary>
public enum SessionOrder
{
    /// <summary>By latest activity, newest first.</summary>
    Recent = 0,

    /// <summary>By number of traces, most first.</summary>
    Busiest = 1,

    /// <summary>By total cost, highest first.</summary>
    Costliest = 2,
}
