using Pulse.Core.Ingest;

namespace Pulse.Core.Query;

/// <summary>
/// Which users to list or total: those with a trace that started in the window
/// (docs/decisions/0052). Typed, so that no request text ever becomes SQL.
/// </summary>
public sealed record UserFilter
{
    public required TimeWindow Window { get; init; }

    /// <summary><see cref="SpanStatus.Error"/>: with a failed trace in the window; <see cref="SpanStatus.Ok"/>: without one.</summary>
    public SpanStatus? Status { get; init; }

    /// <summary>Only this user, exactly.</summary>
    public string? UserRef { get; init; }
}

/// <summary>
/// The order of a user list. Only <see cref="Recent"/> has further pages; the
/// other orders return the top of the window.
/// </summary>
public enum UserOrder
{
    /// <summary>By total cost, highest first.</summary>
    Costliest = 0,

    /// <summary>By number of traces, most first.</summary>
    Busiest = 1,

    /// <summary>By number of failed traces, most first.</summary>
    Failing = 2,

    /// <summary>By latest activity, newest first.</summary>
    Recent = 3,
}
