using Pulse.Core.Metrics;
using Pulse.Core.Pricing;

namespace Pulse.Core.Simulation;

/// <summary>
/// Model calls of one group (a day, a feature or a user) on one source model.
/// Token counts and the recorded cost cover only calls whose cost Pulse knows;
/// the others are counted in <see cref="UnpricedCalls"/>. The cache counts are
/// parts of <see cref="InputTokens"/> (docs/decisions/0042).
/// </summary>
public sealed record SwapUsage(
    string? Key,
    string Provider,
    string Model,
    long Calls,
    long InputTokens,
    long OutputTokens,
    decimal RecordedCostUsd,
    long UnpricedCalls,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0);

/// <summary>How many calls a model answered in the window, and its latency histogram.</summary>
public sealed record ObservedLatency(string Provider, string Model, long Calls, IReadOnlyList<int> Histogram);

/// <summary>A window's model calls, grouped per UTC day (<c>yyyy-MM-dd</c>), per feature and per user.</summary>
public sealed record SwapUsageReport(
    IReadOnlyList<SwapUsage> Days,
    IReadOnlyList<SwapUsage> Features,
    IReadOnlyList<SwapUsage> Users,
    IReadOnlyList<ObservedLatency> Latency);

/// <summary>What a group's priced calls cost, and what they would have cost on the target model.</summary>
public sealed record SwapLine(
    string? Key,
    long Calls,
    long InputTokens,
    long OutputTokens,
    decimal RecordedCostUsd,
    decimal SimulatedCostUsd,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0);

/// <summary>One source model's calls, and how many of them had no known cost.</summary>
public sealed record SwapModel(
    string Provider,
    string Model,
    long Calls,
    long InputTokens,
    long OutputTokens,
    decimal RecordedCostUsd,
    decimal SimulatedCostUsd,
    long UnpricedCalls,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0);

/// <summary>Median and p95 latency of <see cref="Calls"/> observed calls; <c>null</c> without calls.</summary>
public sealed record LatencyEstimate(long Calls, double? P50Ms, double? P95Ms)
{
    public static LatencyEstimate From(IEnumerable<ObservedLatency> observed)
    {
        ArgumentNullException.ThrowIfNull(observed);
        long calls = 0;
        IReadOnlyList<int> histogram = [];
        foreach (var row in observed)
        {
            calls += row.Calls;
            histogram = LatencyHistogram.Merge(histogram, row.Histogram);
        }

        return new LatencyEstimate(calls, LatencyHistogram.Percentile(histogram, 0.50), LatencyHistogram.Percentile(histogram, 0.95));
    }
}

/// <summary>The recorded traffic next to the same traffic on <see cref="Target"/>.</summary>
public sealed record ModelSwapResult(
    ModelPricePoint Target,
    SwapLine Totals,
    long UnpricedCalls,
    IReadOnlyList<SwapLine> Days,
    IReadOnlyList<SwapLine> Features,
    IReadOnlyList<SwapLine> Users,
    IReadOnlyList<SwapModel> Models,
    LatencyEstimate RecordedLatency,
    LatencyEstimate TargetLatency);

/// <summary>
/// The Model Swap Simulator (docs/decisions/0022): re-prices the recorded token
/// counts of model calls at another model's price. Only calls whose cost Pulse
/// recorded are compared, so both sides cover the same calls. Cached input is
/// priced at the target's cache prices, as if it hit the cache as often, and
/// every write at its default-lifetime price (docs/decisions/0042). The target's
/// latency is estimated from its own calls in the same project and window.
/// </summary>
public static class ModelSwap
{
    /// <summary>Features and users listed: the costliest.</summary>
    public const int MaxGroups = 10;

    public static ModelSwapResult Simulate(
        ModelPricePoint target, (string Provider, string Model)? source, SwapUsageReport usage, PriceBook prices, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(prices);

        var days = Lines(target, usage.Days).OrderBy(l => l.Key, StringComparer.Ordinal).ToList();
        var models = usage.Days
            .GroupBy(u => (u.Provider, u.Model))
            .Select(g =>
            {
                var line = Line(target, null, g);
                return new SwapModel(
                    g.Key.Provider,
                    g.Key.Model,
                    line.Calls,
                    line.InputTokens,
                    line.OutputTokens,
                    line.RecordedCostUsd,
                    line.SimulatedCostUsd,
                    g.Sum(u => u.UnpricedCalls),
                    line.CacheReadTokens,
                    line.CacheWriteTokens);
            })
            .OrderByDescending(m => m.RecordedCostUsd)
            .ThenBy(m => m.Provider, StringComparer.Ordinal)
            .ThenBy(m => m.Model, StringComparer.Ordinal)
            .ToList();

        var totals = Line(target, null, usage.Days);
        var recorded = usage.Latency.Where(l => source is not { } s || (l.Provider == s.Provider && l.Model == s.Model));
        var onTarget = usage.Latency.Where(l => prices.Find(l.Provider, l.Model, at) is { } price
            && string.Equals(price.Provider, target.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(price.Model, target.Model, StringComparison.OrdinalIgnoreCase));

        return new ModelSwapResult(
            target,
            totals,
            usage.Days.Sum(u => u.UnpricedCalls),
            days,
            Costliest(Lines(target, usage.Features)),
            Costliest(Lines(target, usage.Users.Where(u => u.Key is not null))),
            models,
            LatencyEstimate.From(recorded),
            LatencyEstimate.From(onTarget));
    }

    private static IEnumerable<SwapLine> Lines(ModelPricePoint target, IEnumerable<SwapUsage> usage) =>
        usage.GroupBy(u => u.Key).Select(g => Line(target, g.Key, g));

    private static SwapLine Line(ModelPricePoint target, string? key, IEnumerable<SwapUsage> usage)
    {
        long calls = 0, input = 0, output = 0, read = 0, written = 0;
        decimal recorded = 0;
        foreach (var u in usage)
        {
            calls += u.Calls;
            input += u.InputTokens;
            output += u.OutputTokens;
            recorded += u.RecordedCostUsd;
            read += u.CacheReadTokens;
            written += u.CacheWriteTokens;
        }

        var simulated = target.CostOf(input, output, new CacheUsage(read, written, 0)).Cost;
        return new SwapLine(key, calls, input, output, recorded, simulated, read, written);
    }

    private static List<SwapLine> Costliest(IEnumerable<SwapLine> lines) =>
    [
        .. lines
            .Where(l => l.Calls > 0)
            .OrderByDescending(l => l.RecordedCostUsd)
            .ThenBy(l => l.Key, StringComparer.Ordinal)
            .Take(MaxGroups),
    ];
}
