using System.Globalization;

namespace Pulse.Llm;

/// <summary>
/// What a model call made through <see cref="PulseHandler"/> throws instead of reaching the
/// provider, when the project's budget is used up and its Budget Guard policy is
/// <c>block</c>. Catch it to fall back, queue the work, or tell the user.
/// </summary>
public sealed class BudgetExceededException : Exception
{
    /// <summary>An exception with a generic message.</summary>
    public BudgetExceededException()
        : this("Pulse Budget Guard: the budget is used up.")
    {
    }

    /// <summary>An exception with <paramref name="message"/>.</summary>
    /// <param name="message">What happened.</param>
    public BudgetExceededException(string message)
        : base(message)
    {
        Provider = "";
    }

    /// <summary>An exception with <paramref name="message"/>, caused by <paramref name="innerException"/>.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public BudgetExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
        Provider = "";
    }

    internal BudgetExceededException(string provider, string? model, string? period, decimal? spentUsd, decimal? limitUsd, bool unreachable)
        : base(Describe(provider, model, period, spentUsd, limitUsd, unreachable))
    {
        Provider = provider;
        Model = model;
        Period = period;
        SpentUsd = spentUsd;
        LimitUsd = limitUsd;
        Unreachable = unreachable;
    }

    /// <summary>The provider the call was for, such as <c>openai</c>.</summary>
    public string Provider { get; }

    /// <summary>The model the call asked for, if the request named one.</summary>
    public string? Model { get; }

    /// <summary><c>day</c> or <c>month</c>: the budget that is used up.</summary>
    public string? Period { get; }

    /// <summary>What the period has cost so far, in US dollars.</summary>
    public decimal? SpentUsd { get; }

    /// <summary>The period's limit, in US dollars.</summary>
    public decimal? LimitUsd { get; }

    /// <summary>True when Pulse could not be reached and <see cref="PulseOptions.GuardOnError"/> is <see cref="GuardFailureMode.Closed"/>.</summary>
    public bool Unreachable { get; }

    /// <summary><c>daily budget</c>, <c>monthly budget</c>, or <c>budget</c> for any other period.</summary>
    internal static string Budget(string? period) => period switch
    {
        "day" => "daily budget",
        "month" => "monthly budget",
        _ => "budget",
    };

    /// <summary>An amount the way people read it: <c>$1,520.50</c>.</summary>
    internal static string Usd(decimal value) => "$" + value.ToString("#,##0.00", CultureInfo.InvariantCulture);

    private static string Describe(string provider, string? model, string? period, decimal? spentUsd, decimal? limitUsd, bool unreachable)
    {
        var target = model is null ? provider : $"{provider}/{model}";
        string reason;
        if (unreachable)
        {
            reason = "Pulse could not be reached and GuardOnError is Closed";
        }
        else
        {
            var limit = limitUsd is { } cap ? $" of {Usd(cap)}" : "";
            var spent = spentUsd is { } cost ? $" ({Usd(cost)} spent)" : "";
            reason = $"the {Budget(period)}{limit} is used up{spent}";
        }

        return $"Pulse Budget Guard: {reason}, so {target} was not called.";
    }
}
