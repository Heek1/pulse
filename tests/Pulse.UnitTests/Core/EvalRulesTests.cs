using System.Diagnostics;
using Pulse.Core.Evals;

namespace Pulse.UnitTests.Core;

public sealed class EvalRulesTests
{
    [Theory]
    [InlineData("Your REFUND is on its way.", true, "Contains \"refund\".")]
    [InlineData("We cannot help with that.", false, "Does not contain \"refund\".")]
    public void Contains_IgnoresCase(string reply, bool passed, string reason) =>
        EvalCheck.Create(EvalRule.Contains, "refund").Check(reply).ShouldBe(new EvalOutcome(passed, reason));

    [Theory]
    [InlineData("As an AI language model, I cannot.", false, "Contains \"as an ai\".")]
    [InlineData("Here is your order status.", true, "Does not contain \"as an ai\".")]
    public void NotContains_FailsWhenTheTextIsThere(string reply, bool passed, string reason) =>
        EvalCheck.Create(EvalRule.NotContains, "as an ai").Check(reply).ShouldBe(new EvalOutcome(passed, reason));

    [Fact]
    public void Matches_IgnoresCase_AndQuotesThePattern()
    {
        var check = EvalCheck.Create(EvalRule.Matches, @"order #\d{5}");

        check.Check("Your Order #12345 shipped.").ShouldBe(new EvalOutcome(true, @"Matches /order #\d{5}/."));
        check.Check("Your order shipped.").ShouldBe(new EvalOutcome(false, @"No match for /order #\d{5}/."));
    }

    [Fact]
    public void Matches_TakesLinearTime_OnAPatternThatWouldBacktrack()
    {
        var check = EvalCheck.Create(EvalRule.Matches, "^(a+)+$");
        var reply = new string('a', 50_000) + "!";

        var watch = Stopwatch.StartNew();
        check.Check(reply).Passed.ShouldBeFalse();
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("""{"answer": 42}""", true, "A JSON object.")]
    [InlineData("  [1, 2, 3]  ", true, "A JSON array.")]
    [InlineData("```json\n{\"answer\": 42}\n```", true, "A JSON object.")]
    [InlineData("```\n[true]\n```", true, "A JSON array.")]
    [InlineData("\"just a string\"", false, "JSON, but not an object or an array.")]
    [InlineData("Sure! {\"answer\": 42}", false, "Not valid JSON (line 1, position 1).")]
    [InlineData("{\"answer\": 42,\n  oops}", false, "Not valid JSON (line 2, position 3).")]
    public void Json_AcceptsAnObjectOrArray_InACodeFenceToo(string reply, bool passed, string reason) =>
        EvalCheck.Create(EvalRule.Json, null).Check(reply).ShouldBe(new EvalOutcome(passed, reason));

    [Fact]
    public void Json_NeverQuotesTheReply()
    {
        var outcome = EvalCheck.Create(EvalRule.Json, null).Check("secret-token-123 is not JSON");

        outcome.Passed.ShouldBeFalse();
        outcome.Reason.ShouldNotContain("secret");
    }

    [Theory]
    [InlineData(1000, true, "1,000 characters, within 1,000.")]
    [InlineData(1001, false, "1,001 characters, over 1,000.")]
    public void MaxLength_CountsCharacters(int length, bool passed, string reason) =>
        EvalCheck.Create(EvalRule.MaxLength, "1000").Check(new string('x', length)).ShouldBe(new EvalOutcome(passed, reason));

    [Theory]
    [InlineData(EvalRule.Contains, null)]
    [InlineData(EvalRule.Contains, "   ")]
    [InlineData(EvalRule.NotContains, "")]
    [InlineData(EvalRule.Matches, null)]
    [InlineData(EvalRule.Matches, "(unclosed")]
    [InlineData(EvalRule.Matches, @"(\w)\1")]
    [InlineData(EvalRule.Matches, "(?=lookahead)")]
    [InlineData(EvalRule.Json, "anything")]
    [InlineData(EvalRule.MaxLength, "0")]
    [InlineData(EvalRule.MaxLength, "100001")]
    [InlineData(EvalRule.MaxLength, "-5")]
    [InlineData(EvalRule.MaxLength, "12.5")]
    [InlineData(EvalRule.MaxLength, null)]
    public void Problem_RefusesValuesTheRuleCannotUse(EvalRule rule, string? value)
    {
        EvalRules.Problem(rule, value).ShouldNotBeNull();
        Should.Throw<ArgumentException>(() => EvalCheck.Create(rule, value));
    }

    [Fact]
    public void Problem_ExplainsTheEngineLimits() =>
        EvalRules.Problem(EvalRule.Matches, "(?<=x)y").ShouldBe("Patterns cannot use lookarounds, backreferences, atomic groups or conditionals.");

    [Fact]
    public void Problem_LimitsTheTextAndPatternLengths()
    {
        EvalRules.Problem(EvalRule.Contains, new string('x', EvalRules.MaxTextLength)).ShouldBeNull();
        EvalRules.Problem(EvalRule.Contains, new string('x', EvalRules.MaxTextLength + 1)).ShouldNotBeNull();
        EvalRules.Problem(EvalRule.Matches, new string('x', EvalRules.MaxPatternLength)).ShouldBeNull();
        EvalRules.Problem(EvalRule.Matches, new string('x', EvalRules.MaxPatternLength + 1)).ShouldNotBeNull();
    }

    [Fact]
    public void Names_RoundTrip()
    {
        foreach (var rule in Enum.GetValues<EvalRule>())
        {
            EvalRules.TryParse(EvalRules.Name(rule), out var parsed).ShouldBeTrue();
            parsed.ShouldBe(rule);
        }

        EvalRules.Names.ShouldBe(Enum.GetValues<EvalRule>().Select(EvalRules.Name));
        EvalRules.TryParse("Contains", out _).ShouldBeFalse();
        EvalRules.TryParse(null, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("draft_answer", "claude-opus-5-5", true)]
    [InlineData("", null, false)]
    [InlineData(null, "has space", false)]
    public void FilterProblem_ChecksTheSpanNameAndModel(string? spanName, string? model, bool valid) =>
        (EvalRules.FilterProblem(spanName, model) is null).ShouldBe(valid);

    [Theory]
    [InlineData("Mentions a refund", true)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void NameProblem_NeedsAVisibleName(string? name, bool valid) =>
        (EvalRules.NameProblem(name) is null).ShouldBe(valid);
}
