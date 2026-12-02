namespace Pulse.Core.Retention;

/// <summary>
/// How long Pulse keeps traces and spans. Each allowed period is its own
/// partition of the <c>traces</c> and <c>spans</c> tables, sub-partitioned by
/// day, so expiring data is a <c>DROP TABLE</c> of one daily partition — never a
/// slow <c>DELETE</c> (docs/decisions/0008).
/// </summary>
public static class RetentionPolicy
{
    /// <summary>The retention periods a project can choose, in days.</summary>
    public static IReadOnlyList<short> AllowedDays { get; } = [1, 7, 30, 90];

    /// <summary>Retention for new projects.</summary>
    public const short DefaultDays = 30;

    /// <summary>Whether <paramref name="days"/> is one of <see cref="AllowedDays"/>.</summary>
    public static bool IsAllowed(int days)
    {
        foreach (var allowed in AllowedDays)
        {
            if (allowed == days)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The oldest storage day a retention class still keeps on <paramref name="today"/>.
    /// Data is kept for at least <paramref name="days"/> full days after it was
    /// received and dropped within the following day.
    /// </summary>
    public static DateOnly OldestKeptDay(DateOnly today, int days)
    {
        if (!IsAllowed(days))
        {
            throw new ArgumentOutOfRangeException(nameof(days), days, "Not an allowed retention period.");
        }

        return today.AddDays(-days);
    }
}
