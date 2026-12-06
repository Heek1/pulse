using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Pulse.Core.Budgets;

/// <summary>What the SDK does once a limit is reached (docs/decisions/0026).</summary>
public enum BudgetPolicy
{
    /// <summary>Log a warning and mark the span.</summary>
    Warn,

    /// <summary>Call a cheaper model of the same provider instead, where a pair is configured.</summary>
    Downgrade,

    /// <summary>Raise <c>BudgetExceeded</c> before calling the provider.</summary>
    Block,
}

/// <summary>A model and the cheaper one of the same provider the SDK calls instead once a limit is reached.</summary>
public sealed record ModelDowngrade(string Provider, string From, string To);

/// <summary>The limits on a budget and its settings, and the names they go by on the wire.</summary>
public static partial class BudgetRules
{
    public const decimal MinUsd = 0.01m;
    public const decimal MaxUsd = 1_000_000m;
    public const int MaxDowngrades = 20;
    public const int MaxModelLength = 128;

    /// <summary>The policy as the API and the SDK spell it.</summary>
    public static string Name(BudgetPolicy policy) => policy switch
    {
        BudgetPolicy.Warn => "warn",
        BudgetPolicy.Downgrade => "downgrade",
        BudgetPolicy.Block => "block",
        _ => throw new ArgumentOutOfRangeException(nameof(policy)),
    };

    public static string Name(BudgetState state) => state switch
    {
        BudgetState.Ok => "ok",
        BudgetState.Nearing => "nearing",
        BudgetState.Exceeded => "exceeded",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public static string Name(BudgetPeriod period) => period == BudgetPeriod.Day ? "day" : "month";

    public static bool TryParsePolicy(string? value, out BudgetPolicy policy)
    {
        (var known, policy) = value switch
        {
            "warn" => (true, BudgetPolicy.Warn),
            "downgrade" => (true, BudgetPolicy.Downgrade),
            "block" => (true, BudgetPolicy.Block),
            _ => (false, BudgetPolicy.Warn),
        };
        return known;
    }

    /// <summary>A limit is a whole number of cents from $0.01 to $1,000,000.</summary>
    public static bool IsValidLimit(decimal usd) => usd >= MinUsd && usd <= MaxUsd && decimal.Round(usd, 2) == usd;

    /// <summary>
    /// Checks the pairs of a downgrade policy: a provider and two different models
    /// of it, each model downgraded at most once, at most <see cref="MaxDowngrades"/>.
    /// Returns what is wrong, or <see langword="null"/>.
    /// </summary>
    public static string? DowngradeProblem(IReadOnlyList<ModelDowngrade> downgrades)
    {
        ArgumentNullException.ThrowIfNull(downgrades);
        if (downgrades.Count > MaxDowngrades)
        {
            return $"At most {MaxDowngrades} pairs.";
        }

        var seen = new HashSet<(string, string)>();
        foreach (var pair in downgrades)
        {
            if (pair?.Provider is not { } provider || !ProviderPattern().IsMatch(provider))
            {
                return "Each pair names a provider: lowercase letters, digits, dots, dashes or underscores.";
            }

            if (!IsModel(pair.From) || !IsModel(pair.To))
            {
                return $"Each pair names two models of 1 to {MaxModelLength} visible ASCII characters.";
            }

            if (string.Equals(pair.From, pair.To, StringComparison.Ordinal))
            {
                return $"{pair.Provider}/{pair.From} cannot be downgraded to itself.";
            }

            if (!seen.Add((provider, pair.From!)))
            {
                return $"{pair.Provider}/{pair.From} is listed twice.";
            }
        }

        return null;
    }

    /// <summary>Model ids are visible ASCII: no spaces, and nothing that could disguise one id as another.</summary>
    public static bool IsModel([NotNullWhen(true)] string? model) =>
        model is { Length: > 0 and <= MaxModelLength } && model.All(c => c is > ' ' and <= '~');

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderPattern();
}
