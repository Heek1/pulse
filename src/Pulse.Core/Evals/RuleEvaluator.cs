using System.Text.Json;
using Pulse.Core.Ingest;
using Pulse.Core.Replay;

namespace Pulse.Core.Evals;

/// <summary>An enabled rule evaluator, ready to check the calls it applies to (docs/decisions/0044).</summary>
public sealed record RuleEvaluator(Guid Id, string? SpanName, string? Model, EvalCheck Check)
{
    /// <summary>Whether a span is a model call this evaluator checks.</summary>
    public bool Applies(SpanKind kind, string spanName, string? model) =>
        kind == SpanKind.Llm
        && (SpanName is null || string.Equals(SpanName, spanName, StringComparison.Ordinal))
        && (Model is null || string.Equals(Model, model, StringComparison.Ordinal));
}

/// <summary>One evaluator's verdict on one call.</summary>
public readonly record struct RuleVerdict(Guid EvaluatorId, EvalOutcome Outcome);

/// <summary>Runs a project's rule evaluators on one call's reply.</summary>
public static class RuleChecks
{
    /// <summary>
    /// The verdicts of the evaluators that apply to the call. A call stored without
    /// its reply (content capture off, or the reply cut short) gets none. An
    /// evaluator that throws is reported to <paramref name="failed"/> and skipped,
    /// so one bad check never stops the others.
    /// </summary>
    public static IReadOnlyList<RuleVerdict> Run(
        IReadOnlyList<RuleEvaluator> evaluators,
        SpanKind kind,
        string spanName,
        string? model,
        JsonElement? output,
        Action<Guid, Exception>? failed = null)
    {
        ArgumentNullException.ThrowIfNull(evaluators);
        List<RuleVerdict>? verdicts = null;
        string? reply = null;
        var read = false;
        foreach (var evaluator in evaluators)
        {
            if (!evaluator.Applies(kind, spanName, model))
            {
                continue;
            }

            if (!read)
            {
                reply = ReplayPrompts.OutputText(output);
                read = true;
            }

            if (reply is null)
            {
                return [];
            }

            try
            {
                (verdicts ??= []).Add(new RuleVerdict(evaluator.Id, evaluator.Check.Check(reply)));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failed?.Invoke(evaluator.Id, exception);
            }
        }

        return verdicts ?? (IReadOnlyList<RuleVerdict>)[];
    }
}
