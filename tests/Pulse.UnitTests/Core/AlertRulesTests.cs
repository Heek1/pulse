using System.Text;
using System.Text.Json;
using Pulse.Core.Alerts;
using Pulse.Core.Metrics;

namespace Pulse.UnitTests.Core;

public sealed class AlertRulesTests
{
    private static readonly AlertCondition ErrorsAbove3 = new(AlertMetric.ErrorRate, AlertComparison.Above, 3, 10);

    private static AlertWindow Window(long calls, long errors = 0, decimal cost = 0m, double latencyMs = 100) =>
        new(calls, errors, cost, Histogram(calls, latencyMs));

    private static int[] Histogram(long calls, double latencyMs)
    {
        var histogram = new int[LatencyHistogram.BucketCount];
        histogram[LatencyHistogram.BucketOf(latencyMs)] = (int)calls;
        return histogram;
    }

    [Fact]
    public void ARuleThatStartsBreaching_Fires_AndStaysFiringWhileItBreaches()
    {
        var fired = AlertRules.Evaluate(AlertState.Ok, ErrorsAbove3, Window(calls: 100, errors: 4));
        fired.ShouldBe(new AlertDecision(AlertState.Firing, 4.0, AlertTransition.Fired));

        var still = AlertRules.Evaluate(AlertState.Firing, ErrorsAbove3, Window(calls: 100, errors: 5));
        still.ShouldBe(new AlertDecision(AlertState.Firing, 5.0, AlertTransition.None));
    }

    [Fact]
    public void ARuleThatStopsBreaching_Resolves()
    {
        var resolved = AlertRules.Evaluate(AlertState.Firing, ErrorsAbove3, Window(calls: 100, errors: 3));

        resolved.ShouldBe(new AlertDecision(AlertState.Ok, 3.0, AlertTransition.Resolved));
    }

    [Fact]
    public void TooFewCallsForARate_SayNothing_SoAFiringRuleResolves()
    {
        // One failed call out of two is not a 50 % error rate worth waking anyone for.
        var quiet = AlertRules.Evaluate(AlertState.Ok, ErrorsAbove3, Window(calls: 2, errors: 1));
        quiet.ShouldBe(new AlertDecision(AlertState.Ok, null, AlertTransition.None));

        var resolved = AlertRules.Evaluate(AlertState.Firing, ErrorsAbove3, AlertWindow.Empty);
        resolved.ShouldBe(new AlertDecision(AlertState.Ok, null, AlertTransition.Resolved));
    }

    [Fact]
    public void Cost_IsTheSpendInTheWindow()
    {
        var costOverAnHour = new AlertCondition(AlertMetric.Cost, AlertComparison.Above, 5, 60);

        AlertRules.Evaluate(AlertState.Ok, costOverAnHour, Window(calls: 1, cost: 5.01m)).Transition.ShouldBe(AlertTransition.Fired);
        AlertRules.Evaluate(AlertState.Ok, costOverAnHour, Window(calls: 1, cost: 5m)).Transition.ShouldBe(AlertTransition.None);
    }

    [Fact]
    public void P95Latency_IsReadFromTheHistogram()
    {
        var slow = new AlertCondition(AlertMetric.P95Latency, AlertComparison.Above, 2_000, 15);

        var decision = AlertRules.Evaluate(AlertState.Ok, slow, Window(calls: 50, latencyMs: 2_400));

        decision.Transition.ShouldBe(AlertTransition.Fired);
        decision.Value!.Value.ShouldBe(2_400, tolerance: 2_400 * 0.1);
        AlertRules.Evaluate(AlertState.Ok, slow, Window(calls: 5, latencyMs: 2_400)).Value.ShouldBeNull();
    }

    [Fact]
    public void Below_CatchesTrafficThatStopped()
    {
        var silence = new AlertCondition(AlertMetric.Calls, AlertComparison.Below, 1, 30);

        AlertRules.Evaluate(AlertState.Ok, silence, AlertWindow.Empty).ShouldBe(new AlertDecision(AlertState.Firing, 0, AlertTransition.Fired));
        AlertRules.Evaluate(AlertState.Firing, silence, Window(calls: 1)).Transition.ShouldBe(AlertTransition.Resolved);
    }

    [Theory]
    [InlineData("error_rate", AlertMetric.ErrorRate)]
    [InlineData("cost", AlertMetric.Cost)]
    [InlineData("p95_latency", AlertMetric.P95Latency)]
    [InlineData("calls", AlertMetric.Calls)]
    public void Metrics_RoundTripThroughTheirNames(string name, AlertMetric metric)
    {
        AlertRules.TryParseMetric(name, out var parsed).ShouldBeTrue();
        parsed.ShouldBe(metric);
        AlertRules.Name(metric).ShouldBe(name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ErrorRate")]
    [InlineData("latency")]
    public void UnknownNames_AreRefused(string? name)
    {
        AlertRules.TryParseMetric(name, out _).ShouldBeFalse();
        AlertRules.TryParseComparison(name, out _).ShouldBeFalse();
        AlertRules.TryParseState(name, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(AlertMetric.ErrorRate, 3, null)]
    [InlineData(AlertMetric.ErrorRate, 0.25, null)]
    [InlineData(AlertMetric.ErrorRate, 100, null)]
    [InlineData(AlertMetric.ErrorRate, 100.01, "From 0 to 100 for error_rate.")]
    [InlineData(AlertMetric.ErrorRate, -1, "From 0 to 100 for error_rate.")]
    [InlineData(AlertMetric.ErrorRate, 2.125, "At most two decimals.")]
    [InlineData(AlertMetric.Cost, 5, null)]
    [InlineData(AlertMetric.Cost, 1_000_001, "From 0 to 1,000,000 for cost.")]
    [InlineData(AlertMetric.Calls, 1.5, "A whole number of calls.")]
    [InlineData(AlertMetric.P95Latency, double.NaN, "From 0 to 3,600,000 for p95_latency.")]
    [InlineData(AlertMetric.P95Latency, double.PositiveInfinity, "From 0 to 3,600,000 for p95_latency.")]
    public void Thresholds_StayWithinTheirMetricsRange(AlertMetric metric, double threshold, string? problem) =>
        AlertRules.ThresholdProblem(metric, threshold).ShouldBe(problem);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1440, true)]
    [InlineData(1441, false)]
    public void Windows_AreOneMinuteToADay(int minutes, bool valid) => AlertRules.IsValidWindow(minutes).ShouldBe(valid);

    [Theory]
    [InlineData("Checkout errors", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("tab\there", false)]
    [InlineData(null, false)]
    public void Names_AreShortPlainText(string? name, bool valid) => AlertRules.IsValidName(name).ShouldBe(valid);

    [Fact]
    public void Names_AreAtMostEightyCharacters()
    {
        AlertRules.IsValidName(new string('a', 80)).ShouldBeTrue();
        AlertRules.IsValidName(new string('a', 81)).ShouldBeFalse();
    }
}

public sealed class AlertPayloadTests
{
    private static readonly AlertPayloadProject Shop = new(Guid.Parse("0193a7c2-0000-7000-8000-000000000001"), "Shop");
    private static readonly AlertPayloadRule CheckoutErrors = new(Guid.Parse("0193a7c2-0000-7000-8000-0000000000aa"), "Checkout errors", "error_rate", "above", 3, 10);

    [Fact]
    public void ThePayload_SaysWhatHappenedInASentence_AndCarriesTheNumbers()
    {
        var at = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var delivery = Guid.Parse("0193a7c2-0000-7000-8000-0000000000dd");
        var payload = AlertPayloads.Create(AlertDeliveryKind.Firing, delivery, at, Shop, CheckoutErrors, 4.2, at, null);

        payload.Text.ShouldBe("Checkout errors is firing in Shop: error rate above 3% over the last 10 minutes, now 4.2%.");
        var json = Encoding.UTF8.GetString(AlertPayloads.Serialize(payload));
        json.ShouldBe(
            """{"type":"alert.firing","deliveryId":"0193a7c2-0000-7000-8000-0000000000dd","createdAt":"2026-12-06T12:00:00+00:00","text":"Checkout errors is firing in Shop: error rate above 3% over the last 10 minutes, now 4.2%.","project":{"id":"0193a7c2-0000-7000-8000-000000000001","name":"Shop"},"rule":{"id":"0193a7c2-0000-7000-8000-0000000000aa","name":"Checkout errors","metric":"error_rate","comparison":"above","threshold":3,"windowMinutes":10},"value":4.2,"firedAt":"2026-12-06T12:00:00+00:00","resolvedAt":null}""");
        JsonDocument.Parse(json).RootElement.GetProperty("type").GetString().ShouldBe("alert.firing");
    }

    [Theory]
    [InlineData(AlertDeliveryKind.Resolved, 1.5, "Checkout errors resolved in Shop: error rate above 3% over the last 10 minutes no longer holds, now 1.5%.")]
    [InlineData(AlertDeliveryKind.Resolved, null, "Checkout errors resolved in Shop: error rate above 3% over the last 10 minutes no longer holds, now not enough data.")]
    [InlineData(AlertDeliveryKind.Test, null, "Test from Pulse for Checkout errors in Shop: error rate above 3% over the last 10 minutes.")]
    public void Sentences_ReadNaturally(AlertDeliveryKind kind, double? value, string sentence) =>
        AlertPayloads.Sentence(kind, Shop, CheckoutErrors, value).ShouldBe(sentence);

    [Theory]
    [InlineData("cost", "above", 5, 60, "cost above $5.00 over the last hour")]
    [InlineData("p95_latency", "above", 2500, 15, "p95 latency above 2,500 ms over the last 15 minutes")]
    [InlineData("calls", "below", 1, 120, "calls below 1 call over the last 2 hours")]
    [InlineData("error_rate", "above", 2.5, 1440, "error rate above 2.5% over the last day")]
    public void Conditions_UseTheMetricsUnit(string metric, string comparison, double threshold, int window, string text) =>
        AlertPayloads.Condition(new AlertPayloadRule(Guid.Empty, "r", metric, comparison, threshold, window)).ShouldBe(text);
}
