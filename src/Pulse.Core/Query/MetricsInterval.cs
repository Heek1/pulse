namespace Pulse.Core.Query;

/// <summary>
/// The step of a metrics time series. Series are read from per-minute rollups,
/// so the finest step is one minute; the number of points per series is capped
/// so that a chart never asks for more than it can draw.
/// </summary>
public sealed record MetricsInterval(string Name, TimeSpan Step)
{
    /// <summary>The most points a requested interval may produce per series.</summary>
    public const int MaxPoints = 500;

    /// <summary>The automatic interval keeps series at or below this many points.</summary>
    public const int TargetPoints = 200;

    public static IReadOnlyList<MetricsInterval> All { get; } =
    [
        new("1m", TimeSpan.FromMinutes(1)),
        new("5m", TimeSpan.FromMinutes(5)),
        new("15m", TimeSpan.FromMinutes(15)),
        new("1h", TimeSpan.FromHours(1)),
        new("6h", TimeSpan.FromHours(6)),
        new("1d", TimeSpan.FromDays(1)),
    ];

    public static bool TryParse(string? name, out MetricsInterval interval)
    {
        interval = All.FirstOrDefault(i => i.Name == name)!;
        return interval is not null;
    }

    /// <summary>The finest interval that keeps the window at or below <see cref="TargetPoints"/> points.</summary>
    public static MetricsInterval For(TimeWindow window) =>
        All.FirstOrDefault(i => i.Points(window) <= TargetPoints) ?? All[^1];

    /// <summary>How many points a series over <paramref name="window"/> can have.</summary>
    public long Points(TimeWindow window) => (long)Math.Ceiling(window.Length / Step);
}
