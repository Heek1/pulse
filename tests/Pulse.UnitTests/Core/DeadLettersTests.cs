using System.Text;
using System.Text.Json;
using Pulse.Core.Ingest;

namespace Pulse.UnitTests.Core;

/// <summary>What a dead letter keeps and for how long (docs/decisions/0041).</summary>
public sealed class DeadLettersTests
{
    private static readonly DateTimeOffset Received = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Project = Guid.Parse("0193a0c4-0000-7000-8000-000000000001");

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 7)]
    [InlineData(30, 7)]
    [InlineData(90, 7)]
    public void ADeadLetter_IsKeptForTheRetention_ButNeverMoreThanSevenDays(short retentionDays, int keptDays) =>
        DeadLetters.ExpiresAt(Received, retentionDays).ShouldBe(Received.AddDays(keptDays));

    [Fact]
    public void TheSummary_CountsSpansAndTraces_AndKeepsFiveDistinctNamesInOrder()
    {
        var traceA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var traceB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        string[] names = ["chat", "search", "chat", "rerank", "tool", "answer", "summarise", "extra"];
        var spans = names.Select((name, i) => Span(i % 2 == 0 ? traceA : traceB, i + 1, name)).ToList();

        var summary = DeadLetters.Summarize(Body(spans)).ShouldNotBeNull();

        summary.ProjectId.ShouldBe(Project);
        summary.ReceivedAt.ShouldBe(Received);
        summary.RetentionDays.ShouldBe((short)30);
        (summary.Spans, summary.Traces).ShouldBe((8, 2));
        summary.Names.ShouldBe(["chat", "search", "rerank", "tool", "answer"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"version":2,"projectId":"0193a0c4-0000-7000-8000-000000000001","spans":[]}""")]
    [InlineData("[1,2,3]")]
    public void ABodyThisVersionCannotRead_HasNoSummary(string body) =>
        DeadLetters.Summarize(Encoding.UTF8.GetBytes(body)).ShouldBeNull();

    [Fact]
    public void TheStoredError_IsCutAtAThousandCharacters_WithoutNulCharacters()
    {
        DeadLetters.StoredError(new string('x', 1_500)).Length.ShouldBe(DeadLetters.MaxErrorLength);
        DeadLetters.StoredError("bad\0data").ShouldBe("baddata");
        DeadLetters.StoredError("  ").ShouldBe("Unknown error.");
        DeadLetters.StoredError(null).ShouldBe("Unknown error.");
    }

    [Fact]
    public void SpanNames_LoseNulCharacters()
    {
        var summary = DeadLetters.Summarize(Body([Span(Guid.NewGuid(), 1, "a\0b")])).ShouldNotBeNull();
        summary.Names.ShouldBe(["ab"]);
    }

    private static IngestSpan Span(Guid traceId, long spanId, string name) => new(
        traceId, spanId, null, SpanKind.Chain, name, Received.AddSeconds(-2), Received.AddSeconds(-1), SpanStatus.Ok, null,
        null, null, null, null, null, null, null, null);

    private static byte[] Body(IReadOnlyList<IngestSpan> spans) => JsonSerializer.SerializeToUtf8Bytes(
        new IngestEnvelope(IngestEnvelope.CurrentVersion, Project, 30, Guid.CreateVersion7(), Received, spans),
        IngestJson.Envelope);
}
