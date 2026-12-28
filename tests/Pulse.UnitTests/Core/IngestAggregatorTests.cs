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
    public void Rollups_SumWhatThePromptCacheReadWroteAndSaved()
    {
        StoredSpan[] spans =
        [
            Span(1, SpanKind.Llm, Noon, 100, SpanStatus.Ok, "anthropic", "claude-sonnet-4-6", 10_000, 100, 0.01m) with
            {
                CacheReadTokens = 8_000, CacheWriteTokens = 0, CacheSavedUsd = 0.0216m,
            },
            Span(2, SpanKind.Llm, Noon.AddSeconds(1), 100, SpanStatus.Ok, "anthropic", "claude-sonnet-4-6", 10_000, 100, 0.04m) with
            {
                CacheReadTokens = 0, CacheWriteTokens = 10_000, CacheSavedUsd = -0.0075m,
            },
            Span(3, SpanKind.Llm, Noon.AddSeconds(2), 100, SpanStatus.Ok, "anthropic", "claude-sonnet-4-6", 500, 100, 0.003m),
        ];

        var rollup = IngestAggregator.Rollups(spans).ShouldHaveSingleItem();

        (rollup.CacheReadTokens, rollup.CacheWriteTokens, rollup.CacheSavedUsd).ShouldBe((8_000L, 10_000L, 0.0141m));
        rollup.InputTokens.ShouldBe(20_500);
    }

    [Fact]
    public void Rollups_CountTheFirstTokenOfOnlyTheCallsThatStreamed()
    {
        StoredSpan[] spans =
        [
            Span(1, SpanKind.Llm, Noon, 2_000, SpanStatus.Ok, "openai", "gpt-4.1", 10, 10, 0.01m) with { FirstTokenMs = 300 },
            Span(2, SpanKind.Llm, Noon.AddSeconds(1), 2_000, SpanStatus.Ok, "openai", "gpt-4.1", 10, 10, 0.01m) with { FirstTokenMs = 600 },
            Span(3, SpanKind.Llm, Noon.AddSeconds(2), 2_000, SpanStatus.Ok, "openai", "gpt-4.1", 10, 10, 0.01m),
            Span(4, SpanKind.Llm, Noon, 2_000, SpanStatus.Ok, "openai", "gpt-5-nano", 10, 10, 0.01m),
        ];

        var rollups = IngestAggregator.Rollups(spans).ToDictionary(r => r.Key.Model);

        var streamed = rollups["gpt-4.1"].FirstTokenHistogram.ShouldNotBeNull();
        streamed.Sum().ShouldBe(2);
        (streamed[LatencyHistogram.BucketOf(300)], streamed[LatencyHistogram.BucketOf(600)]).ShouldBe((1, 1));
        rollups["gpt-4.1"].LatencyHistogram.Sum().ShouldBe(3);
        rollups["gpt-5-nano"].FirstTokenHistogram.ShouldBeEmpty();
    }

    [Fact]
    public void Privacy_CountsMaskedValuesPerHourKindAndSpanName()
    {
        StoredSpan[] spans =
        [
            Masked(1, Noon.AddMinutes(5), "answer_ticket", ("email", 2), ("card", 1)),
            Masked(2, Noon.AddMinutes(59), "answer_ticket", ("email", 3)),
            Masked(3, Noon.AddMinutes(10), "refund", ("email", 1)),
            Masked(4, Noon.AddMinutes(61), "answer_ticket", ("email", 4)),
            Span(5, SpanKind.Llm, Noon, 100, SpanStatus.Ok, "openai", "gpt-4.1", 1, 1, null) with { Name = "plain" },
        ];

        var rows = IngestAggregator.Privacy(spans)
            .OrderBy(r => r.Key.Bucket).ThenBy(r => r.Key.SpanName).ThenBy(r => r.Key.Kind)
            .Select(r => (r.Key.Bucket, r.Key.SpanName, r.Key.Kind, r.Masked, r.Spans))
            .ToList();

        rows.ShouldBe(
        [
            (Noon, "answer_ticket", "card", 1L, 1),
            (Noon, "answer_ticket", "email", 5L, 2),
            (Noon, "refund", "email", 1L, 1),
            (Noon.AddHours(1), "answer_ticket", "email", 4L, 1),
        ]);
        IngestAggregator.Privacy(spans).ShouldAllBe(r => r.Key.ProjectId == Project);
    }

    [Fact]
    public void Prompts_CountModelCallsPerHourPromptVersionAndModel()
    {
        StoredSpan[] spans =
        [
            Prompted(1, Noon.AddMinutes(5), "answer_ticket", "3", "claude-sonnet-5-5", 400, SpanStatus.Ok, 0.004m),
            Prompted(2, Noon.AddMinutes(50), "answer_ticket", "3", "claude-sonnet-5-5", 600, SpanStatus.Error, 0.002m),
            Prompted(3, Noon.AddMinutes(10), "answer_ticket", "4", "claude-sonnet-5-5", 300, SpanStatus.Ok, null),
            Prompted(4, Noon.AddMinutes(70), "answer_ticket", "3", "claude-sonnet-5-5", 500, SpanStatus.Ok, 0.003m),
            Prompted(5, Noon.AddMinutes(20), "classify_ticket", null, "claude-haiku-5-5", 100, SpanStatus.Ok, 0.0001m),
            Span(6, SpanKind.Llm, Noon, 100, SpanStatus.Ok, "anthropic", "claude-sonnet-5-5", 10, 10, 0.001m),
            Span(7, SpanKind.Chain, Noon, 900, SpanStatus.Ok, null, null, null, null, null) with { PromptName = "answer_ticket", PromptVersion = "3" },
        ];

        var rows = IngestAggregator.Prompts(spans)
            .OrderBy(r => r.Key.Bucket).ThenBy(r => r.Key.Name).ThenBy(r => r.Key.Version)
            .ToList();

        rows.Select(r => (r.Key.Bucket, r.Key.Name, r.Key.Version, r.Key.Model, r.Calls, r.PricedCalls, r.Errors)).ShouldBe(
        [
            (Noon, "answer_ticket", "3", "claude-sonnet-5-5", 2, 2, 1),
            (Noon, "answer_ticket", "4", "claude-sonnet-5-5", 1, 0, 0),
            (Noon, "classify_ticket", "", "claude-haiku-5-5", 1, 1, 0),
            (Noon.AddHours(1), "answer_ticket", "3", "claude-sonnet-5-5", 1, 1, 0),
        ]);
        var first = rows[0];
        first.Key.ProjectId.ShouldBe(Project);
        (first.InputTokens, first.OutputTokens).ShouldBe((200L, 100L));
        first.CostUsd.ShouldBe(0.006m);
        first.DurationMsSum.ShouldBe(1000);
        first.LatencyHistogram.Sum().ShouldBe(2);
    }

    [Fact]
    public void Prompts_KeepACallWithoutAModel_UnderAnEmptyModel()
    {
        var row = IngestAggregator.Prompts([Prompted(1, Noon, "answer_ticket", "3", null, 100, SpanStatus.Ok, null)]).ShouldHaveSingleItem();

        row.Key.Model.ShouldBe("");
    }

    [Fact]
    public void HourOf_TruncatesToTheUtcHour() =>
        IngestAggregator.HourOf(new DateTimeOffset(2026, 12, 2, 14, 7, 59, 999, TimeSpan.FromHours(2)))
            .ShouldBe(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void MinuteOf_TruncatesToTheUtcMinute() =>
        IngestAggregator.MinuteOf(new DateTimeOffset(2026, 12, 2, 14, 7, 59, 999, TimeSpan.FromHours(2)))
            .ShouldBe(new DateTimeOffset(2026, 12, 2, 12, 7, 0, TimeSpan.Zero));

    private static StoredSpan Span(
        long id, SpanKind kind, DateTimeOffset started, double durationMs, SpanStatus status,
        string? provider, string? model, int? input, int? output, decimal? cost) =>
        new(Project, 30, Day, Trace, id, kind, started, started.AddMilliseconds(durationMs), durationMs, status,
            provider, model, input, output, cost);

    private static StoredSpan Prompted(
        long id, DateTimeOffset started, string name, string? version, string? model, double durationMs, SpanStatus status, decimal? cost) =>
        Span(id, SpanKind.Llm, started, durationMs, status, "anthropic", model, 100, 50, cost) with
        {
            PromptName = name,
            PromptVersion = version,
        };

    private static StoredSpan Masked(long id, DateTimeOffset started, string name, params (string Kind, int Count)[] counts) =>
        Span(id, SpanKind.Chain, started, 10, SpanStatus.Ok, null, null, null, null, null) with
        {
            Name = name,
            Masked = counts.ToDictionary(c => c.Kind, c => c.Count),
        };
}
