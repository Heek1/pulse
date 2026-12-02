using System.Text.Json;
using Pulse.Core.Ingest;

namespace Pulse.UnitTests.Core;

public sealed class SpanBatchValidatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ValidBatch_IsNormalised()
    {
        var span = Valid() with
        {
            StartedAt = new DateTimeOffset(2026, 12, 2, 13, 59, 0, TimeSpan.FromHours(2)),
            EndedAt = new DateTimeOffset(2026, 12, 2, 14, 0, 0, TimeSpan.FromHours(2)),
            Provider = "OpenAI",
            Trace = new TraceRequest { Name = "  answer_ticket ", Tags = ["beta", " beta ", "eu"], UserRef = "user-42" },
        };

        var result = Validate(span);

        result.IsValid.ShouldBeTrue();
        var normalized = result.Spans.ShouldHaveSingleItem();
        normalized.TraceId.ShouldBe(Guid.ParseExact("4bf92f3577b34da6a3ce929d0e0e4736", "N"));
        normalized.Kind.ShouldBe(SpanKind.Llm);
        normalized.Status.ShouldBe(SpanStatus.Ok);
        normalized.StartedAt.Offset.ShouldBe(TimeSpan.Zero);
        normalized.StartedAt.ShouldBe(new DateTimeOffset(2026, 12, 2, 11, 59, 0, TimeSpan.Zero));
        normalized.Provider.ShouldBe("openai");
        normalized.InputTokens.ShouldBe(120);
        normalized.Trace!.Name.ShouldBe("answer_ticket");
        normalized.Trace.Tags.ShouldBe(["beta", "eu"]);
    }

    [Fact]
    public void MissingSpans_IsReported() =>
        SpanBatchValidator.Validate(new SpanBatchRequest(), Now).Errors.Keys.ShouldBe(["spans"]);

    [Fact]
    public void EmptyBatch_IsRejected() =>
        SpanBatchValidator.Validate(new SpanBatchRequest { Spans = [] }, Now).IsValid.ShouldBeFalse();

    [Fact]
    public void BatchesAboveTheLimit_AreRejected()
    {
        var spans = Enumerable.Range(1, IngestLimits.MaxSpans + 1).Select(i => (SpanRequest?)Valid(i)).ToList();

        var result = SpanBatchValidator.Validate(new SpanBatchRequest { Spans = spans }, Now);

        result.Errors["spans"].ShouldHaveSingleItem().ShouldContain("at most 500");
    }

    [Theory]
    [InlineData("traceId")]
    [InlineData("spanId")]
    [InlineData("parentSpanId")]
    [InlineData("kind")]
    [InlineData("name")]
    [InlineData("status")]
    [InlineData("provider")]
    [InlineData("model")]
    [InlineData("inputTokens")]
    [InlineData("attributes")]
    public void InvalidFields_AreReportedWithTheirPath(string field)
    {
        var span = field switch
        {
            "traceId" => Valid() with { TraceId = "00000000000000000000000000000000" },
            "spanId" => Valid() with { SpanId = "xyz" },
            "parentSpanId" => Valid() with { ParentSpanId = Valid().SpanId },
            "kind" => Valid() with { Kind = "LLM" },
            "name" => Valid() with { Name = "   " },
            "status" => Valid() with { Status = "failed" },
            "provider" => Valid() with { Provider = "open ai" },
            "model" => Valid() with { Model = new string('m', IngestLimits.MaxModelLength + 1) },
            "inputTokens" => Valid() with { InputTokens = -1 },
            "attributes" => Valid() with { Attributes = Json("[1, 2]") },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var result = Validate(span);

        result.IsValid.ShouldBeFalse();
        result.Errors.Keys.ShouldContain($"spans[0].{field}");
    }

    [Fact]
    public void TimesMustBeOrderedRecentBoundedAndNotInTheFuture()
    {
        Validate(Valid() with { EndedAt = Now.AddMinutes(-10) }).Errors.Keys.ShouldContain("spans[0].endedAt");
        Validate(Valid() with { StartedAt = Now.AddDays(-2), EndedAt = Now }).Errors["spans[0].endedAt"][0].ShouldContain("24 hours");
        Validate(Valid() with { StartedAt = Now.AddDays(-8), EndedAt = Now.AddDays(-8).AddSeconds(1) }).Errors.Keys.ShouldContain("spans[0].startedAt");
        Validate(Valid() with { EndedAt = Now.AddMinutes(10) }).Errors["spans[0].endedAt"][0].ShouldContain("future");
        Validate(Valid() with { EndedAt = Now.AddMinutes(4) }).IsValid.ShouldBeTrue(); // within clock-skew tolerance
        Validate(Valid() with { StartedAt = null }).Errors.Keys.ShouldContain("spans[0].startedAt");
    }

    [Fact]
    public void DuplicateSpansInOneBatch_AreRejected()
    {
        var result = SpanBatchValidator.Validate(new SpanBatchRequest { Spans = [Valid(), Valid()] }, Now);

        result.Errors.Keys.ShouldBe(["spans[1].spanId"]);
    }

    [Fact]
    public void OversizedInput_IsTruncatedNotRejected()
    {
        var huge = JsonSerializer.Serialize(new { prompt = new string('x', IngestLimits.MaxContentBytes * 2) });

        var result = Validate(Valid() with { Input = Json(huge), Output = Json("""{"text":"short"}""") });

        result.IsValid.ShouldBeTrue();
        var input = result.Spans[0].Input!.Value;
        input.GetProperty(SpanBatchValidator.TruncatedMarker).GetBoolean().ShouldBeTrue();
        input.GetProperty("originalBytes").GetInt32().ShouldBeGreaterThan(IngestLimits.MaxContentBytes);
        input.GetProperty("preview").GetString()!.Length.ShouldBeLessThanOrEqualTo(IngestLimits.TruncatedPreviewLength);
        result.Spans[0].Output!.Value.GetProperty("text").GetString().ShouldBe("short");
    }

    [Fact]
    public void LongErrorMessages_AreTruncated()
    {
        var result = Validate(Valid() with { Status = "error", ErrorMessage = new string('e', 10_000) });

        result.Spans[0].ErrorMessage!.Length.ShouldBe(IngestLimits.MaxErrorMessageLength);
        result.Spans[0].ErrorMessage.ShouldEndWith("…");
    }

    [Fact]
    public void TraceFields_AreCapped()
    {
        var tooManyTags = Enumerable.Range(0, IngestLimits.MaxTags + 1).Select(i => (string?)$"t{i}").ToList();

        Validate(Valid() with { Trace = new TraceRequest { Tags = tooManyTags } }).Errors.Keys.ShouldContain("spans[0].trace.tags");
        Validate(Valid() with { Trace = new TraceRequest { Tags = ["ok", ""] } }).Errors.Keys.ShouldContain("spans[0].trace.tags[1]");
        Validate(Valid() with { Trace = new TraceRequest { UserRef = "a\u0000b" } }).Errors.Keys.ShouldContain("spans[0].trace.userRef");
        Validate(Valid() with { Trace = new TraceRequest { Metadata = Json("\"text\"") } }).Errors.Keys.ShouldContain("spans[0].trace.metadata");
    }

    [Fact]
    public void ErrorReports_AreCapped()
    {
        var spans = Enumerable.Range(1, 100).Select(i => (SpanRequest?)(Valid(i) with { Kind = "bad", Status = "bad" })).ToList();

        var result = SpanBatchValidator.Validate(new SpanBatchRequest { Spans = spans }, Now);

        result.Errors.Values.Sum(messages => messages.Length).ShouldBe(IngestLimits.MaxReportedErrors + 1);
        result.Errors["$"][0].ShouldContain("more problems");
    }

    [Fact]
    public void NullSpanEntries_AreReported() =>
        SpanBatchValidator.Validate(new SpanBatchRequest { Spans = [null] }, Now).Errors.Keys.ShouldBe(["spans[0]"]);

    private static SpanBatchValidation Validate(SpanRequest span) =>
        SpanBatchValidator.Validate(new SpanBatchRequest { Spans = [span] }, Now);

    private static SpanRequest Valid(int spanNumber = 1) => new()
    {
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        SpanId = spanNumber.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
        Kind = "llm",
        Name = "chat.completions",
        StartedAt = Now.AddSeconds(-2),
        EndedAt = Now.AddSeconds(-1),
        Status = "ok",
        Provider = "openai",
        Model = "gpt-4.1",
        InputTokens = 120,
        OutputTokens = 40,
    };

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
