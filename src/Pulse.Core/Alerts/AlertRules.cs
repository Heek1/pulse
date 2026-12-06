using Pulse.Core.Metrics;

namespace Pulse.Core.Alerts;

/// <summary>What an alert rule measures over its window (docs/decisions/0028).</summary>
public enum AlertMetric
{
    /// <summary>Failed calls as a percentage of all calls.</summary>
    ErrorRate,

    /// <summary>What the calls cost, in US dollars.</summary>
    Cost,

    /// <summary>The 95th percentile of call latency, in milliseconds.</summary>
    P95Latency,

    /// <summary>How many model calls there were.</summary>
    Calls,
}

/// <summary>Which side of the threshold breaches.</summary>
public enum AlertComparison
{
    Above,
    Below,
}

public enum AlertState
{
    Ok,
    Firing,
}

/// <summary>What an evaluation changed.</summary>
public enum AlertTransition
{
    None,
    Fired,
    Resolved,
}

/// <summary>A rule's settings as the evaluator needs them.</summary>
public sealed record AlertCondition(AlertMetric Metric, AlertComparison Comparison, double Threshold, int WindowMinutes);

/// <summary>A rule's new state after one evaluation, and the value it saw (null when the window had too little data).</summary>
public sealed record AlertDecision(AlertState State, double? Value, AlertTransition Transition);

/// <summary>
/// The numbers a rule's window of rollups adds up to: every model call in the
/// project from the window's first minute to now.
/// </summary>
public sealed record AlertWindow(long Calls, long Errors, decimal CostUsd, IReadOnlyList<int> Histogram)
{
    public static AlertWindow Empty { get; } = new(0, 0, 0m, []);

    /// <summary>
    /// The metric's value, or <see langword="null"/> when a rate or a percentile
    /// would rest on fewer than <see cref="AlertRules.MinCallsForRates"/> calls.
    /// </summary>
    public double? Value(AlertMetric metric) => metric switch
    {
        AlertMetric.ErrorRate => Calls >= AlertRules.MinCallsForRates ? Math.Round(100.0 * Errors / Calls, 2) : null,
        AlertMetric.Cost => (double)decimal.Round(CostUsd, 6),
        AlertMetric.P95Latency => Calls >= AlertRules.MinCallsForRates && LatencyHistogram.Percentile(Histogram, 0.95) is { } p95
            ? Math.Round(p95, 1)
            : null,
        AlertMetric.Calls => Calls,
        _ => throw new ArgumentOutOfRangeException(nameof(metric)),
    };
}

/// <summary>The limits on alert rules, the names their settings go by, and how a rule is evaluated.</summary>
public static class AlertRules
{
    public const int MaxRulesPerProject = 20;
    public const int MinWindowMinutes = 1;
    public const int MaxWindowMinutes = 1440;
    public const int MaxNameLength = 80;

    /// <summary>Error rate and p95 latency need at least this many calls in the window to mean anything.</summary>
    public const int MinCallsForRates = 10;

    /// <summary>How often the workers evaluate every rule.</summary>
    public static readonly TimeSpan EvaluateEvery = TimeSpan.FromSeconds(30);

    public static string Name(AlertMetric metric) => metric switch
    {
        AlertMetric.ErrorRate => "error_rate",
        AlertMetric.Cost => "cost",
        AlertMetric.P95Latency => "p95_latency",
        AlertMetric.Calls => "calls",
        _ => throw new ArgumentOutOfRangeException(nameof(metric)),
    };

    public static string Name(AlertComparison comparison) => comparison == AlertComparison.Above ? "above" : "below";

    public static string Name(AlertState state) => state == AlertState.Firing ? "firing" : "ok";

    public static bool TryParseMetric(string? value, out AlertMetric metric)
    {
        (var known, metric) = value switch
        {
            "error_rate" => (true, AlertMetric.ErrorRate),
            "cost" => (true, AlertMetric.Cost),
            "p95_latency" => (true, AlertMetric.P95Latency),
            "calls" => (true, AlertMetric.Calls),
            _ => (false, AlertMetric.ErrorRate),
        };
        return known;
    }

    public static bool TryParseComparison(string? value, out AlertComparison comparison)
    {
        (var known, comparison) = value switch
        {
            "above" => (true, AlertComparison.Above),
            "below" => (true, AlertComparison.Below),
            _ => (false, AlertComparison.Above),
        };
        return known;
    }

    public static bool TryParseState(string? value, out AlertState state)
    {
        (var known, state) = value switch
        {
            "ok" => (true, AlertState.Ok),
            "firing" => (true, AlertState.Firing),
            _ => (false, AlertState.Ok),
        };
        return known;
    }

    /// <summary>The largest threshold that makes sense for a metric; the smallest is 0.</summary>
    public static double MaxThreshold(AlertMetric metric) => metric switch
    {
        AlertMetric.ErrorRate => 100,
        AlertMetric.Cost => 1_000_000,
        AlertMetric.P95Latency => 3_600_000,
        AlertMetric.Calls => 100_000_000,
        _ => throw new ArgumentOutOfRangeException(nameof(metric)),
    };

    /// <summary>
    /// What is wrong with a threshold, or <see langword="null"/>. Calls are whole
    /// numbers; the others have at most two decimals.
    /// </summary>
    public static string? ThresholdProblem(AlertMetric metric, double threshold)
    {
        var max = MaxThreshold(metric);
        if (!double.IsFinite(threshold) || threshold < 0 || threshold > max)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"From 0 to {max:#,0} for {Name(metric)}.");
        }

        var decimals = metric == AlertMetric.Calls ? 0 : 2;
        if (Math.Round(threshold, decimals) == threshold)
        {
            return null;
        }

        return decimals == 0 ? "A whole number of calls." : "At most two decimals.";
    }

    public static bool IsValidWindow(int minutes) => minutes is >= MinWindowMinutes and <= MaxWindowMinutes;

    /// <summary>A name is 1 to 80 characters with no control characters, and not only spaces.</summary>
    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= MaxNameLength } && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);

    public static bool Breaches(AlertComparison comparison, double value, double threshold) =>
        comparison == AlertComparison.Above ? value > threshold : value < threshold;

    /// <summary>
    /// One evaluation: a rule that starts breaching fires; one that stops
    /// breaching, or no longer has enough data to say, resolves.
    /// </summary>
    public static AlertDecision Evaluate(AlertState current, AlertCondition condition, AlertWindow window)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(window);

        var value = window.Value(condition.Metric);
        var breaching = value is { } v && Breaches(condition.Comparison, v, condition.Threshold);
        return (current, breaching) switch
        {
            (AlertState.Ok, true) => new AlertDecision(AlertState.Firing, value, AlertTransition.Fired),
            (AlertState.Firing, false) => new AlertDecision(AlertState.Ok, value, AlertTransition.Resolved),
            _ => new AlertDecision(current, value, AlertTransition.None),
        };
    }
}
