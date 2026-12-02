using Pulse.Core.Metrics;

namespace Pulse.UnitTests.Core;

public sealed class LatencyHistogramTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.99, 0)]
    [InlineData(double.NaN, 0)]
    [InlineData(-5, 0)]
    [InlineData(1, 1)]
    [InlineData(1.18, 1)]
    [InlineData(1.2, 2)]
    [InlineData(2, 5)]
    [InlineData(1_048_576, LatencyHistogram.BucketCount - 1)]
    [InlineData(double.PositiveInfinity, LatencyHistogram.BucketCount - 1)]
    public void BucketOf_PlacesDurationsOnTheLogScale(double milliseconds, int expected) =>
        LatencyHistogram.BucketOf(milliseconds).ShouldBe(expected);

    [Fact]
    public void EveryDuration_FallsWithinItsBucketsBounds()
    {
        var random = new Random(42);
        for (var i = 0; i < 10_000; i++)
        {
            var duration = Math.Exp(random.NextDouble() * 14); // 1 ms … ~20 minutes
            var bucket = LatencyHistogram.BucketOf(duration);

            duration.ShouldBeGreaterThanOrEqualTo(LatencyHistogram.LowerBound(bucket));
            duration.ShouldBeLessThan(LatencyHistogram.UpperBound(bucket));
        }
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.95)]
    [InlineData(0.99)]
    public void Percentiles_AreWithinTenPercentOfTheTrueValue(double quantile)
    {
        var durations = Enumerable.Range(1, 20_000).Select(i => i * 0.5).ToArray(); // 0.5 ms … 10 s
        var exact = durations[(int)Math.Ceiling(quantile * durations.Length) - 1];

        var estimate = LatencyHistogram.Percentile(LatencyHistogram.Create(durations), quantile)!.Value;

        Math.Abs(estimate - exact).ShouldBeLessThan(exact * 0.10);
    }

    [Fact]
    public void Merging_EqualsTheHistogramOfAllDurations()
    {
        double[] first = [3, 40, 41, 900];
        double[] second = [2, 40, 70_000];

        LatencyHistogram.Merge(LatencyHistogram.Create(first), LatencyHistogram.Create(second))
            .ShouldBe(LatencyHistogram.Create([.. first, .. second]));
    }

    [Fact]
    public void Percentile_OfAnEmptyHistogram_IsUnknown() =>
        LatencyHistogram.Percentile(new int[LatencyHistogram.BucketCount], 0.5).ShouldBeNull();
}
