using System.Globalization;
using System.Text.Json;
using Pulse.Core.Budgets;

namespace Pulse.Core.Replay;

/// <summary>An edited turn as a client sends it.</summary>
public sealed record ReplayTurn(string? Role, string? Text);

/// <summary>Limits on what a replay may ask a provider for (docs/decisions/0035).</summary>
public static class ReplayRules
{
    /// <summary>The token limit when the span recorded none.</summary>
    public const int DefaultMaxTokens = 1024;

    /// <summary>The highest token limit a replay may ask for: it is spent on the project's own key.</summary>
    public const int MaxTokens = 8192;

    public static readonly string ModelProblem = string.Create(
        CultureInfo.InvariantCulture, $"A model id of 1 to {BudgetRules.MaxModelLength} visible ASCII characters, such as gpt-4.1-mini.");

    public static readonly string MaxTokensProblem = string.Create(
        CultureInfo.InvariantCulture, $"From 1 to {MaxTokens} tokens.");

    public static bool IsModel(string? model) => BudgetRules.IsModel(model);

    public static bool IsMaxTokens(int maxTokens) => maxTokens is >= 1 and <= MaxTokens;

    /// <summary>
    /// The token limit the span recorded (<c>gen_ai.request.max_tokens</c>), held to
    /// <see cref="MaxTokens"/>, or <see cref="DefaultMaxTokens"/> without one.
    /// </summary>
    public static int RecordedMaxTokens(JsonElement? attributes)
    {
        if (attributes is { ValueKind: JsonValueKind.Object } values
            && values.TryGetProperty("gen_ai.request.max_tokens", out var recorded)
            && recorded.ValueKind == JsonValueKind.Number
            && recorded.TryGetInt64(out var tokens)
            && tokens >= 1)
        {
            return (int)Math.Min(tokens, MaxTokens);
        }

        return DefaultMaxTokens;
    }

    /// <summary>
    /// An owner's edited prompt: system instructions, if any, and turns that are
    /// each <c>user</c> or <c>assistant</c> with text, ending with a user turn.
    /// </summary>
    public static ReplayPromptReading Edited(string? system, IReadOnlyList<ReplayTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (turns.Count > ReplayPrompts.MaxMessages)
        {
            return new ReplayPromptReading(null, ReplayPrompts.TooLong);
        }

        var messages = new List<ReplayMessage>(turns.Count);
        foreach (var turn in turns)
        {
            if (turn.Role is not (ReplayMessage.User or ReplayMessage.Assistant))
            {
                return new ReplayPromptReading(null, "Each turn is from the user or the assistant.");
            }

            if (string.IsNullOrWhiteSpace(turn.Text))
            {
                return new ReplayPromptReading(null, "Each turn needs some text.");
            }

            messages.Add(new ReplayMessage(turn.Role, turn.Text));
        }

        return ReplayPrompts.Validate(new ReplayPrompt(string.IsNullOrWhiteSpace(system) ? null : system, messages));
    }
}
