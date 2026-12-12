using System.Text.Json;
using Pulse.Core.Evals;
using Pulse.Core.Ingest;

namespace Pulse.UnitTests.Core;

public sealed class RuleChecksTests
{
    private static readonly Guid RefundId = Guid.Parse("0193b3a0-0000-7000-8000-000000000001");
    private static readonly Guid ShortId = Guid.Parse("0193b3a0-0000-7000-8000-000000000002");

    private static readonly RuleEvaluator Refund = new(RefundId, null, null, EvalCheck.Create(EvalRule.Contains, "refund"));

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData(SpanKind.Llm, "answer", "gpt-5", true)]
    [InlineData(SpanKind.Tool, "answer", "gpt-5", false)]
    [InlineData(SpanKind.Llm, "draft", "gpt-5", false)]
    [InlineData(SpanKind.Llm, "answer", "gpt-5-mini", false)]
    [InlineData(SpanKind.Llm, "answer", null, false)]
    public void Applies_ToModelCallsMatchingBothFilters(SpanKind kind, string name, string? model, bool applies) =>
        new RuleEvaluator(RefundId, "answer", "gpt-5", Refund.Check).Applies(kind, name, model).ShouldBe(applies);

    [Fact]
    public void Applies_ToEveryModelCall_WithoutFilters()
    {
        Refund.Applies(SpanKind.Llm, "anything", null).ShouldBeTrue();
        Refund.Applies(SpanKind.Retrieval, "anything", null).ShouldBeFalse();
    }

    [Fact]
    public void Run_ChecksTheReplyTextWithEveryEvaluatorThatApplies()
    {
        RuleEvaluator[] evaluators =
        [
            Refund,
            new(ShortId, null, null, EvalCheck.Create(EvalRule.MaxLength, "10")),
            new(Guid.NewGuid(), "other", null, EvalCheck.Create(EvalRule.Json, null)),
        ];

        var verdicts = RuleChecks.Run(evaluators, SpanKind.Llm, "answer", "gpt-5", Json("""{"content":"Your refund is on its way."}"""));

        verdicts.ShouldBe(
        [
            new RuleVerdict(RefundId, new EvalOutcome(true, "Contains \"refund\".")),
            new RuleVerdict(ShortId, new EvalOutcome(false, "26 characters, over 10.")),
        ]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"pulseTruncated":true,"bytes":40000}""")]
    [InlineData("""{"finish_reason":"stop"}""")]
    public void Run_SkipsACallStoredWithoutItsReply(string? output) =>
        RuleChecks.Run([Refund], SpanKind.Llm, "answer", null, output is null ? null : Json(output)).ShouldBeEmpty();

    [Fact]
    public void Run_IgnoresSpansThatAreNotModelCalls() =>
        RuleChecks.Run([Refund], SpanKind.Tool, "lookup", null, Json("\"refund\"")).ShouldBeEmpty();

    [Fact]
    public void Run_ReportsAFailingEvaluator_AndKeepsTheOthers()
    {
        var broken = new RuleEvaluator(ShortId, null, null, null!);
        var failures = new List<Guid>();

        var verdicts = RuleChecks.Run([broken, Refund], SpanKind.Llm, "answer", null, Json("\"Refund issued.\""), (id, _) => failures.Add(id));

        verdicts.ShouldBe([new RuleVerdict(RefundId, new EvalOutcome(true, "Contains \"refund\"."))]);
        failures.ShouldBe([ShortId]);
    }
}
