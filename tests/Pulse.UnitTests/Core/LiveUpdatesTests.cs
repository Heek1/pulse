using System.Text;
using Pulse.Core.Ingest;
using Pulse.Core.Live;

namespace Pulse.UnitTests.Core;

public sealed class LiveUpdatesTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Shop = Guid.Parse("0193a7c2-0000-7000-8000-000000000001");
    private static readonly Guid Bank = Guid.Parse("0193a7c2-0000-7000-8000-000000000002");

    [Fact]
    public void AWrite_IsAnnouncedOncePerProject_NewestTraceFirst()
    {
        var older = Guid.Parse("4bf92f35-77b3-4da6-a3ce-929d0e0e4736");
        var newer = Guid.Parse("00f067aa-0ba9-02b7-0000-000000000001");
        var updates = LiveUpdates.From(
        [
            Increment(Shop, older, Noon, Noon.AddSeconds(2), spans: 3, errors: 1),
            Increment(Bank, older, Noon, Noon.AddSeconds(1), spans: 1, errors: 0),
            Increment(Shop, newer, Noon.AddSeconds(1), Noon.AddSeconds(5), spans: 2, errors: 0),
        ]);

        updates.Count.ShouldBe(2);
        var shop = updates.Single(u => u.ProjectId == Shop);
        shop.Traces.ShouldBe(
        [
            new LiveTrace("00f067aa0ba902b70000000000000001", Noon.AddSeconds(1), Noon.AddSeconds(5), 2, 0),
            new LiveTrace("4bf92f3577b34da6a3ce929d0e0e4736", Noon, Noon.AddSeconds(2), 3, 1),
        ]);
        shop.More.ShouldBe(0);
        updates.Single(u => u.ProjectId == Bank).Traces.ShouldHaveSingleItem().Spans.ShouldBe(1);
    }

    [Fact]
    public void ABigWrite_NamesTheNewestHundredTraces_AndCountsTheRest()
    {
        var update = LiveUpdates.From(
            [.. Enumerable.Range(0, 130).Select(i => Increment(Shop, Guid.NewGuid(), Noon, Noon.AddMilliseconds(i), spans: 1, errors: 0))]).Single();

        update.Traces.Count.ShouldBe(LiveUpdates.MaxTraces);
        update.More.ShouldBe(30);
        update.Traces[0].EndedAt.ShouldBe(Noon.AddMilliseconds(129));
        update.Traces[^1].EndedAt.ShouldBe(Noon.AddMilliseconds(30));
    }

    [Fact]
    public void Merging_NamesATraceOnce_WithEverythingItGot()
    {
        var trace = Guid.NewGuid();
        var first = LiveUpdates.From([Increment(Shop, trace, Noon, Noon.AddSeconds(1), spans: 2, errors: 0)]).Single() with { More = 4 };
        var second = LiveUpdates.From(
        [
            Increment(Shop, trace, Noon.AddMilliseconds(-300), Noon.AddSeconds(3), spans: 1, errors: 1),
            Increment(Shop, Guid.NewGuid(), Noon, Noon.AddSeconds(2), spans: 1, errors: 0),
        ]).Single();
        second = second with { More = 1 };

        var merged = LiveUpdates.Merge(first, second);

        merged.Traces.Count.ShouldBe(2);
        merged.Traces[0].ShouldBe(new LiveTrace(TraceIds.FormatTraceId(trace), Noon.AddMilliseconds(-300), Noon.AddSeconds(3), 3, 1));
        merged.More.ShouldBe(5);
        Should.Throw<ArgumentException>(() => LiveUpdates.Merge(first, second with { ProjectId = Bank }));
    }

    [Fact]
    public void Counts_StopAtTheLargestInteger()
    {
        var trace = Guid.NewGuid();
        var huge = LiveUpdates.From([Increment(Shop, trace, Noon, Noon, spans: int.MaxValue - 1, errors: 0)]).Single() with { More = int.MaxValue };

        var merged = LiveUpdates.Merge(huge, huge);

        merged.Traces.ShouldHaveSingleItem().Spans.ShouldBe(int.MaxValue);
        merged.More.ShouldBe(int.MaxValue);
    }

    [Fact]
    public void TheMessage_IsTheJsonTheDashboardReads()
    {
        var update = LiveUpdates.From(
            [Increment(Shop, Guid.Parse("4bf92f35-77b3-4da6-a3ce-929d0e0e4736"), Noon, Noon.AddSeconds(2), spans: 3, errors: 1)]).Single();

        var json = Encoding.UTF8.GetString(LiveUpdates.Serialize(update));

        json.ShouldBe(
            """{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[{"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","startedAt":"2026-12-06T12:00:00+00:00","endedAt":"2026-12-06T12:00:02+00:00","spans":3,"errors":1}],"more":0}""");
        LiveUpdates.TryParse(Encoding.UTF8.GetBytes(json), out var parsed).ShouldBeTrue();
        parsed.ProjectId.ShouldBe(Shop);
        parsed.Traces.ShouldBe(update.Traces);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","more":0}""")]
    [InlineData("""{"projectId":"00000000-0000-0000-0000-000000000000","traces":[],"more":0}""")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[],"more":-1}""")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[null],"more":0}""")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[{"traceId":"4BF92F3577B34DA6A3CE929D0E0E4736","startedAt":"2026-12-06T12:00:00Z","endedAt":"2026-12-06T12:00:01Z","spans":1,"errors":0}],"more":0}""")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[{"traceId":"4bf92f35","startedAt":"2026-12-06T12:00:00Z","endedAt":"2026-12-06T12:00:01Z","spans":1,"errors":0}],"more":0}""")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[{"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","startedAt":"2026-12-06T12:00:00Z","endedAt":"2026-12-06T12:00:01Z","spans":0,"errors":0}],"more":0}""")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[{"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","startedAt":"2026-12-06T12:00:00Z","endedAt":"2026-12-06T12:00:01Z","spans":1,"errors":2}],"more":0}""")]
    [InlineData("""{"projectId":"0193a7c2-0000-7000-8000-000000000001","traces":[{"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","startedAt":"2026-12-06T12:00:01Z","endedAt":"2026-12-06T12:00:00Z","spans":1,"errors":0}],"more":0}""")]
    public void AMalformedMessage_IsRefused(string json)
    {
        LiveUpdates.TryParse(Encoding.UTF8.GetBytes(json), out _).ShouldBeFalse();
    }

    [Fact]
    public void AMessageTooLongOrNamingTooManyTraces_IsRefused()
    {
        var many = new LiveUpdate(
            Shop,
            [.. Enumerable.Range(0, LiveUpdates.MaxTraces + 1).Select(_ => new LiveTrace(TraceIds.FormatTraceId(Guid.NewGuid()), Noon, Noon, 1, 0))],
            0);

        LiveUpdates.TryParse(LiveUpdates.Serialize(many), out _).ShouldBeFalse();
        LiveUpdates.TryParse(new byte[LiveUpdates.MaxMessageBytes + 1], out _).ShouldBeFalse();
    }

    private static TraceIncrement Increment(Guid project, Guid trace, DateTimeOffset started, DateTimeOffset ended, int spans, int errors) =>
        new(new TraceKey(project, trace, DateOnly.FromDateTime(started.UtcDateTime), 14), started, ended,
            errors > 0 ? SpanStatus.Error : SpanStatus.Ok, spans, errors, 0, 0, 0m);
}
