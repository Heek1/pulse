namespace Pulse.Core.Budgets;

/// <summary>
/// What <c>GET /v1/guard</c> answers and the SDK acts on (docs/decisions/0026).
/// The SDK applies <see cref="Policy"/> only while <see cref="State"/> is <c>exceeded</c>.
/// </summary>
/// <param name="Active">Whether the project has a budget that has been evaluated recently.</param>
/// <param name="State"><c>ok</c>, <c>nearing</c> or <c>exceeded</c>.</param>
/// <param name="Period"><c>day</c> or <c>month</c>: the period that set the state, if any.</param>
/// <param name="Policy"><c>warn</c>, <c>downgrade</c> or <c>block</c>, when active.</param>
/// <param name="SpentUsd">What the deciding period has spent.</param>
/// <param name="LimitUsd">The deciding period's limit.</param>
/// <param name="Downgrades">The model pairs of a downgrade policy.</param>
/// <param name="EvaluatedAt">When the state was worked out.</param>
/// <param name="RefreshSeconds">How often the SDK should ask again.</param>
public sealed record GuardState(
    bool Active,
    string State,
    string? Period,
    string? Policy,
    decimal? SpentUsd,
    decimal? LimitUsd,
    IReadOnlyList<ModelDowngrade> Downgrades,
    DateTimeOffset? EvaluatedAt,
    int RefreshSeconds)
{
    /// <summary>The SDK's refresh interval, which is also the worker's.</summary>
    public const int RefreshEverySeconds = 30;

    /// <summary>No budget, not evaluated yet, or the worker is down: the app carries on.</summary>
    public static GuardState Inactive { get; } = new(false, "ok", null, null, null, null, [], null, RefreshEverySeconds);

    /// <summary>The state for a project with a budget.</summary>
    public static GuardState From(BudgetPolicy policy, IReadOnlyList<ModelDowngrade> downgrades, BudgetStatus status)
    {
        ArgumentNullException.ThrowIfNull(downgrades);
        ArgumentNullException.ThrowIfNull(status);
        var deciding = status.Deciding;
        return new GuardState(
            true,
            BudgetRules.Name(status.State),
            status.Period is { } period ? BudgetRules.Name(period) : null,
            BudgetRules.Name(policy),
            deciding?.Forecast.SpentUsd,
            deciding?.LimitUsd,
            policy == BudgetPolicy.Downgrade ? downgrades : [],
            status.EvaluatedAt,
            RefreshEverySeconds);
    }
}
