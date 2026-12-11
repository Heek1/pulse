using Pulse.Core.Metrics;
using Pulse.Core.Pricing;
using Pulse.Core.Simulation;

namespace Pulse.UnitTests.Core;

public sealed class ModelSwapTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jan2025 = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PriceBook Prices = new(
    [
        new ModelPricePoint("openai", "gpt-4.1", Jan2025, 2.00m, 8.00m),
        new ModelPricePoint("openai", "gpt-4.1-mini", Jan2025, 0.40m, 1.60m),
        new ModelPricePoint("anthropic", "claude-sonnet-4-5", Jan2025, 3.00m, 15.00m),
    ]);

    private static ModelPricePoint Mini => Prices.Find("openai", "gpt-4.1-mini", Now)!;

    [Fact]
    public void RepricesTheRecordedTokenCounts_PerDayFeatureUserAndModel()
    {
        var usage = new SwapUsageReport(
            Days:
            [
                Usage("2026-12-04", "openai", "gpt-4.1", calls: 2, input: 1_000_000, output: 100_000, recorded: 2.8m),
                Usage("2026-12-05", "openai", "gpt-4.1", calls: 1, input: 500_000, output: 50_000, recorded: 1.4m),
                Usage("2026-12-05", "anthropic", "claude-sonnet-4-5", calls: 1, input: 100_000, output: 10_000, recorded: 0.45m),
            ],
            Features:
            [
                Usage("answer_ticket", "openai", "gpt-4.1", calls: 3, input: 1_500_000, output: 150_000, recorded: 4.2m),
                Usage("answer_ticket", "anthropic", "claude-sonnet-4-5", calls: 1, input: 100_000, output: 10_000, recorded: 0.45m),
            ],
            Users:
            [
                Usage("user-1", "openai", "gpt-4.1", calls: 3, input: 1_500_000, output: 150_000, recorded: 4.2m),
                Usage(null, "anthropic", "claude-sonnet-4-5", calls: 1, input: 100_000, output: 10_000, recorded: 0.45m),
            ],
            Latency: []);

        var result = ModelSwap.Simulate(Mini, null, usage, Prices, Now);

        result.Totals.ShouldBe(new SwapLine(null, 4, 1_600_000, 160_000, 4.65m, 0.896m));
        result.Days.Select(d => (d.Key, d.RecordedCostUsd, d.SimulatedCostUsd)).ShouldBe(
            [("2026-12-04", 2.8m, 0.56m), ("2026-12-05", 1.85m, 0.336m)]);
        result.Features.ShouldHaveSingleItem().ShouldBe(new SwapLine("answer_ticket", 4, 1_600_000, 160_000, 4.65m, 0.896m));
        result.Users.ShouldHaveSingleItem().Key.ShouldBe("user-1"); // calls without a user are not listed as one
        result.Models.Select(m => (m.Model, m.RecordedCostUsd, m.SimulatedCostUsd)).ShouldBe(
            [("gpt-4.1", 4.2m, 0.84m), ("claude-sonnet-4-5", 0.45m, 0.056m)]);
    }

    [Fact]
    public void CountsUnpricedCalls_ButLeavesThemOutOfTheComparison()
    {
        var usage = new SwapUsageReport(
            [Usage("2026-12-05", "acme", "secret-model", calls: 0, input: 0, output: 0, recorded: 0, unpriced: 7)],
            [Usage("support", "acme", "secret-model", calls: 0, input: 0, output: 0, recorded: 0, unpriced: 7)],
            [],
            []);

        var result = ModelSwap.Simulate(Mini, null, usage, Prices, Now);

        result.UnpricedCalls.ShouldBe(7);
        result.Totals.Calls.ShouldBe(0);
        result.Totals.SimulatedCostUsd.ShouldBe(0m);
        result.Features.ShouldBeEmpty();
        result.Models.ShouldHaveSingleItem().UnpricedCalls.ShouldBe(7);
    }

    [Fact]
    public void ListsOnlyTheCostliestFeatures()
    {
        var features = Enumerable.Range(1, 15)
            .Select(i => Usage($"feature-{i:00}", "openai", "gpt-4.1", calls: 1, input: i * 1_000, output: 0, recorded: i * 0.002m))
            .ToList();

        var result = ModelSwap.Simulate(Mini, null, new SwapUsageReport([], features, [], []), Prices, Now);

        result.Features.Count.ShouldBe(ModelSwap.MaxGroups);
        result.Features[0].Key.ShouldBe("feature-15");
        result.Features[^1].Key.ShouldBe("feature-06");
    }

    [Fact]
    public void EstimatesLatencyFromTheTargetsOwnCalls_AndComparesTheSwappedOnes()
    {
        var fast = Histogram(milliseconds: 400, calls: 10);
        var slow = Histogram(milliseconds: 4_000, calls: 30);
        var usage = new SwapUsageReport(
            [],
            [],
            [],
            [
                new ObservedLatency("openai", "gpt-4.1-mini-2025-04-14", 10, fast), // a dated id of the target
                new ObservedLatency("openai", "gpt-4.1", 30, slow),
            ]);

        var all = ModelSwap.Simulate(Mini, null, usage, Prices, Now);
        var onlyGpt41 = ModelSwap.Simulate(Mini, ("openai", "gpt-4.1"), usage, Prices, Now);
        var unseen = ModelSwap.Simulate(Prices.Find("anthropic", "claude-sonnet-4-5", Now)!, null, usage, Prices, Now);

        all.TargetLatency.Calls.ShouldBe(10);
        all.TargetLatency.P50Ms!.Value.ShouldBe(400, tolerance: 40);
        all.RecordedLatency.Calls.ShouldBe(40);
        onlyGpt41.RecordedLatency.Calls.ShouldBe(30);
        onlyGpt41.RecordedLatency.P95Ms!.Value.ShouldBe(4_000, tolerance: 400);
        unseen.TargetLatency.ShouldBe(new LatencyEstimate(0, null, null));
    }

    [Fact]
    public void PricesCachedInputAtTheTargetsCachePrices()
    {
        // Claude Sonnet 4.6: $3 input, $15 output, reads $0.30, writes $3.75 (the 1-hour price is not used).
        var sonnet = new ModelPricePoint("anthropic", "claude-sonnet-4-6", Jan2025, 3.00m, 15.00m, 0.30m, 3.75m, 6.00m);
        var cached = Usage("2026-12-05", "openai", "gpt-4.1", calls: 10, input: 1_000_000, output: 10_000, recorded: 1.18m) with
        {
            CacheReadTokens = 800_000,
            CacheWriteTokens = 100_000,
        };
        var usage = new SwapUsageReport([cached], [], [], []);

        var result = ModelSwap.Simulate(sonnet, null, usage, Prices, Now);

        // 100,000 plain × $3 + 800,000 read × $0.30 + 100,000 written × $3.75 + 10,000 output × $15, per million.
        result.Totals.SimulatedCostUsd.ShouldBe(1.065m);
        (result.Totals.CacheReadTokens, result.Totals.CacheWriteTokens).ShouldBe((800_000L, 100_000L));
        result.Models.ShouldHaveSingleItem().SimulatedCostUsd.ShouldBe(1.065m);

        // gpt-4.1-mini has no cache prices: cached input costs its input price.
        ModelSwap.Simulate(Mini, null, usage, Prices, Now).Totals.SimulatedCostUsd.ShouldBe(0.416m);
    }

    private static SwapUsage Usage(
        string? key, string provider, string model, long calls, long input, long output, decimal recorded, long unpriced = 0) =>
        new(key, provider, model, calls, input, output, recorded, unpriced);

    private static int[] Histogram(double milliseconds, int calls) => LatencyHistogram.Create(Enumerable.Repeat(milliseconds, calls));
}
