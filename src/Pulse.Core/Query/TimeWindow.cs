namespace Pulse.Core.Query;

/// <summary>
/// A half-open window <c>[From, To)</c> on event time. Every telemetry query is
/// bounded by one, so PostgreSQL prunes the daily partitions it cannot touch
/// (docs/decisions/0008).
/// </summary>
public readonly record struct TimeWindow
{
    /// <summary>The longest window: the longest retention (90 days) plus slack.</summary>
    public static readonly TimeSpan MaxLength = TimeSpan.FromDays(92);

    /// <summary>The window used when a request names none.</summary>
    public static readonly TimeSpan DefaultLength = TimeSpan.FromHours(24);

    public TimeWindow(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from)
        {
            throw new ArgumentException("The window must end after it starts.", nameof(to));
        }

        if (to - from > MaxLength)
        {
            throw new ArgumentException($"The window may be at most {MaxLength.TotalDays} days long.", nameof(to));
        }

        From = from.ToUniversalTime();
        To = to.ToUniversalTime();
    }

    public DateTimeOffset From { get; }

    public DateTimeOffset To { get; }

    public TimeSpan Length => To - From;

    /// <summary>
    /// The storage days (<c>day</c> column: the UTC day a trace was first received)
    /// that can hold traces which started in this window: one day before it,
    /// for clocks ahead of the server, to two days after it, for late arrivals.
    /// </summary>
    public StorageDays StorageDays => StorageDays.Around(From, To);
}

/// <summary>An inclusive range of storage days.</summary>
public readonly record struct StorageDays(DateOnly First, DateOnly Last)
{
    /// <summary>The storage days for traces that started between <paramref name="from"/> and <paramref name="to"/>.</summary>
    public static StorageDays Around(DateTimeOffset from, DateTimeOffset to) =>
        new(DateOnly.FromDateTime(from.UtcDateTime).AddDays(-1), DateOnly.FromDateTime(to.UtcDateTime).AddDays(2));
}
