using Pulse.Core.Ingest;
using Pulse.Core.Metrics;

namespace Pulse.UnitTests.Core;

public sealed class IngestAggregatorTests
{
    private static readonly Guid Project = Guid.Parse("0193a5a0-0000-7000-8000-000000000001");
    private static readonly Guid Trace = Guid.Parse("4bf92f35-77b3-4da6-a3ce-929d0e0e4736");
    private static readonly DateOnly Day = new(2026, 12, 2);
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Traces_SumCountsTokensAndCost_AndAnyErrorFailsTheTrace()
    {
        StoredSpan[] spans =
        [
            Span(1, SpanKind.Chain, Noon, 900, SpanStatus.Ok, null, null, null, null, null),
            Span(2, SpanKind.Llm, Noon.AddMilliseconds(10), 400, SpanStatus.Ok, "openai", "gpt-4.1", 100, 50, 0.0006m),
            Span(3, SpanKind.Llm, Noon.AddMilliseconds(500), 300, SpanStatus.Error, "openai", "gpt-4.1", 80, null, 0.00016m),
        ];

        var trace = IngestAggregator.Traces(spans).ShouldHaveSingleItem();

        trace.Key.ShouldBe(new TraceKey(Project, Trace, Day, 30));
        trace.StartedAt.ShouldBe(Noon);
        trace.EndedAt.ShouldBe(Noon.AddMilliseconds(900));
        trace.Status.ShouldBe(SpanStatus.Error);
        (trace.SpanCount, trace.ErrorCount).ShouldBe((3, 1));
        (trace.InputTokens, trace.OutputTokens).ShouldBe((180L, 50L));
        trace.CostUsd.ShouldBe(0.00076m);
    }

    [Fact]
    public void Rollups_CoverModelCallsOnly_PerMinute()
    {
        StoredSpan[] spans =
        [
            Span(1, SpanKind.Chain, Noon, 900, SpanStatus.Ok, null, null, null, null, null),
            Span(2, SpanKind.Llm, Noon.AddSeconds(5), 400, SpanStatus.Ok, "openai", "gpt-4.1", 100, 50, 0.0006m),
            Span(3, SpanKind.Llm, Noon.AddSeconds(59), 200, SpanStatus.Error, "openai", "gpt-4.1", 10, 0, 0.00002m),
            Span(4, SpanKind.Llm, Noon.AddSeconds(61), 100, SpanStatus.Ok, "openai", "gpt-4.1", 1, 1, 0.00001m),
            Span(5, SpanKind.Llm, Noon.AddSeconds(5), 100, SpanStatus.Ok, "openai", null, 1, 1, null),
            Span(6, SpanKind.Tool, Noon.AddSeconds(5), 100, SpanStatus.Ok, "openai", "gpt-4.1", 1, 1, null),
        ];

        var rollups = IngestAggregator.Rollups(spans).OrderBy(r => r.Key.Bucket).ToList();

        rollups.Count.ShouldBe(2);
        var first = rollups[0];
        first.Key.ShouldBe(new RollupKey(Project, Noon, "openai", "gpt-4.1"));
        (first.Calls, first.Errors).ShouldBe((2, 1));
        first.CostUsd.ShouldBe(0.00062m);
        first.DurationMsSum.ShouldBe(600);
        first.LatencyHistogram.Sum().ShouldBe(2);
        first.LatencyHistogram[LatencyHistogram.BucketOf(400)].ShouldBe(1);
        rollups[1].Key.Bucket.ShouldBe(Noon.AddMinutes(1));
    }

    [Fact]
    public void MinuteOf_TruncatesToTheUtcMinute() =>
        IngestAggregator.MinuteOf(new DateTimeOffset(2026, 12, 2, 14, 7, 59, 999, TimeSpan.FromHours(2)))
            .ShouldBe(new DateTimeOffset(2026, 12, 2, 12, 7, 0, TimeSpan.Zero));

    private static StoredSpan Span(
        long id, SpanKind kind, DateTimeOffset started, double durationMs, SpanStatus status,
        string? provider, string? model, int? input, int? output, decimal? cost) =>
        new(Project, 30, Day, Trace, id, kind, started, started.AddMilliseconds(durationMs), durationMs, status,
            provider, model, input, output, cost);
}
