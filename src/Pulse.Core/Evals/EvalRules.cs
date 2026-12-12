using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pulse.Core.Budgets;

namespace Pulse.Core.Evals;

/// <summary>What a rule check asks of a reply (docs/decisions/0044).</summary>
public enum EvalRule
{
    /// <summary>The reply contains a text, ignoring case.</summary>
    Contains,

    /// <summary>The reply does not contain a text, ignoring case.</summary>
    NotContains,

    /// <summary>The reply matches a regular expression, ignoring case.</summary>
    Matches,

    /// <summary>The reply is a JSON object or array, with or without a Markdown code fence.</summary>
    Json,

    /// <summary>The reply is at most a number of characters long.</summary>
    MaxLength,
}

/// <summary>One check of one reply: pass or fail, and why in Pulse's words.</summary>
public readonly record struct EvalOutcome(bool Passed, string Reason);

/// <summary>
/// A rule ready to check replies. Built once per evaluator; a pattern is compiled
/// for .NET's non-backtracking engine, so matching takes time in proportion to the
/// reply's length whatever the pattern.
/// </summary>
public sealed class EvalCheck
{
    private readonly EvalRule _rule;
    private readonly string _value;
    private readonly Regex? _pattern;
    private readonly int _maxLength;

    private EvalCheck(EvalRule rule, string value, Regex? pattern, int maxLength)
    {
        _rule = rule;
        _value = value;
        _pattern = pattern;
        _maxLength = maxLength;
    }

    public EvalRule Rule => _rule;

    /// <summary>Builds the check for a rule whose value <see cref="EvalRules.Problem"/> accepted.</summary>
    /// <exception cref="ArgumentException">The value is not valid for the rule.</exception>
    public static EvalCheck Create(EvalRule rule, string? value)
    {
        if (EvalRules.Problem(rule, value) is { } problem)
        {
            throw new ArgumentException(problem, nameof(value));
        }

        return rule switch
        {
            EvalRule.Matches => new EvalCheck(rule, value!, EvalRules.Compile(value!), 0),
            EvalRule.MaxLength => new EvalCheck(rule, value!, null, int.Parse(value!, NumberStyles.None, CultureInfo.InvariantCulture)),
            EvalRule.Json => new EvalCheck(rule, string.Empty, null, 0),
            _ => new EvalCheck(rule, value!, null, 0),
        };
    }

    /// <summary>Checks a reply's text.</summary>
    public EvalOutcome Check(string reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        return _rule switch
        {
            EvalRule.Contains => reply.Contains(_value, StringComparison.OrdinalIgnoreCase)
                ? new(true, $"Contains \"{_value}\".")
                : new(false, $"Does not contain \"{_value}\"."),
            EvalRule.NotContains => reply.Contains(_value, StringComparison.OrdinalIgnoreCase)
                ? new(false, $"Contains \"{_value}\".")
                : new(true, $"Does not contain \"{_value}\"."),
            EvalRule.Matches => _pattern!.IsMatch(reply)
                ? new(true, $"Matches /{_value}/.")
                : new(false, $"No match for /{_value}/."),
            EvalRule.Json => CheckJson(reply),
            EvalRule.MaxLength => reply.Length <= _maxLength
                ? new(true, string.Create(CultureInfo.InvariantCulture, $"{reply.Length:N0} characters, within {_maxLength:N0}."))
                : new(false, string.Create(CultureInfo.InvariantCulture, $"{reply.Length:N0} characters, over {_maxLength:N0}.")),
            _ => throw new InvalidOperationException($"Unknown rule {_rule}."),
        };
    }

    private static EvalOutcome CheckJson(string reply)
    {
        var text = EvalRules.WithoutCodeFence(reply);
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind switch
            {
                JsonValueKind.Object => new(true, "A JSON object."),
                JsonValueKind.Array => new(true, "A JSON array."),
                _ => new(false, "JSON, but not an object or an array."),
            };
        }
        catch (JsonException exception)
        {
            // The parser's own message quotes the reply; only the position is kept.
            return new(false, string.Create(
                CultureInfo.InvariantCulture,
                $"Not valid JSON (line {(exception.LineNumber ?? 0) + 1}, position {(exception.BytePositionInLine ?? 0) + 1})."));
        }
    }
}

/// <summary>Limits, names and validation of evaluators and their rules (docs/decisions/0044).</summary>
public static class EvalRules
{
    public const int MaxEvaluatorsPerProject = 20;
    public const int MaxNameLength = 80;
    public const int MaxSpanNameLength = 200;
    public const int MaxTextLength = 200;
    public const int MaxPatternLength = 300;
    public const int MaxLengthLimit = 100_000;

    /// <summary>The longest reason a result keeps; a rule's own reasons are always shorter.</summary>
    public const int MaxReasonLength = 500;

    /// <summary>The most recent matching calls a preview checks.</summary>
    public const int PreviewCalls = 20;

    /// <summary>The most calls one "check recent calls" request checks, and how far back it looks.</summary>
    public const int RecentCalls = 500;

    public static readonly TimeSpan RecentWindow = TimeSpan.FromDays(7);

    /// <summary>A guard only: the non-backtracking engine does not need it to finish.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    public static IReadOnlyList<string> Names { get; } = ["contains", "not_contains", "matches", "json", "max_length"];

    public static string Name(EvalRule rule) => rule switch
    {
        EvalRule.Contains => "contains",
        EvalRule.NotContains => "not_contains",
        EvalRule.Matches => "matches",
        EvalRule.Json => "json",
        EvalRule.MaxLength => "max_length",
        _ => throw new ArgumentOutOfRangeException(nameof(rule)),
    };

    public static bool TryParse([NotNullWhen(true)] string? name, out EvalRule rule)
    {
        (var known, rule) = name switch
        {
            "contains" => (true, EvalRule.Contains),
            "not_contains" => (true, EvalRule.NotContains),
            "matches" => (true, EvalRule.Matches),
            "json" => (true, EvalRule.Json),
            "max_length" => (true, EvalRule.MaxLength),
            _ => (false, default),
        };
        return known;
    }

    /// <summary>What is wrong with a rule's value, or <see langword="null"/> when it is valid.</summary>
    public static string? Problem(EvalRule rule, string? value)
    {
        switch (rule)
        {
            case EvalRule.Contains or EvalRule.NotContains:
                return value is { Length: > 0 and <= MaxTextLength } && !string.IsNullOrWhiteSpace(value)
                    ? null
                    : $"The text is 1 to {MaxTextLength} characters.";
            case EvalRule.Matches:
                if (value is not { Length: > 0 and <= MaxPatternLength })
                {
                    return $"The pattern is 1 to {MaxPatternLength} characters.";
                }

                try
                {
                    Compile(value);
                    return null;
                }
                catch (NotSupportedException)
                {
                    return "Patterns cannot use lookarounds, backreferences, atomic groups or conditionals.";
                }
                catch (ArgumentException exception)
                {
                    return $"The pattern does not compile: {exception.Message}";
                }

            case EvalRule.Json:
                return value is null ? null : "The json rule takes no value.";
            case EvalRule.MaxLength:
                return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= MaxLengthLimit
                    ? null
                    : string.Create(CultureInfo.InvariantCulture, $"The length is a whole number from 1 to {MaxLengthLimit:N0}.");
            default:
                return "Unknown rule.";
        }
    }

    /// <summary>What is wrong with an evaluator's name, or <see langword="null"/>.</summary>
    public static string? NameProblem(string? name) =>
        name is not null && name.Trim() is { Length: > 0 and <= MaxNameLength }
            ? null
            : $"The name is 1 to {MaxNameLength} characters.";

    /// <summary>What is wrong with the optional filters, or <see langword="null"/>.</summary>
    public static string? FilterProblem(string? spanName, string? model)
    {
        if (spanName is not null && spanName is not { Length: > 0 and <= MaxSpanNameLength })
        {
            return $"The span name is 1 to {MaxSpanNameLength} characters.";
        }

        return model is not null && !BudgetRules.IsModel(model)
            ? $"The model is 1 to {BudgetRules.MaxModelLength} visible ASCII characters."
            : null;
    }

    internal static Regex Compile(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, MatchTimeout);

    /// <summary>The reply without a surrounding Markdown code fence (<c>```json … ```</c>), trimmed.</summary>
    internal static string WithoutCodeFence(string reply)
    {
        var text = reply.Trim();
        if (!text.StartsWith("```", StringComparison.Ordinal))
        {
            return text;
        }

        var firstLine = text.IndexOf('\n', StringComparison.Ordinal);
        if (firstLine < 0)
        {
            return text;
        }

        text = text[(firstLine + 1)..].TrimEnd();
        return text.EndsWith("```", StringComparison.Ordinal) ? text[..^3].Trim() : text;
    }
}
