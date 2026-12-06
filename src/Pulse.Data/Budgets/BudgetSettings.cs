using System.Text.Json;
using Pulse.Core.Budgets;
using Pulse.Data.Entities;

namespace Pulse.Data.Budgets;

/// <summary>A project's budget as the guard reads it.</summary>
public sealed record BudgetSettings(
    decimal? MonthlyUsd, decimal? DailyUsd, BudgetPolicy Policy, IReadOnlyList<ModelDowngrade> Downgrades, DateTimeOffset UpdatedAt)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static BudgetSettings From(Budget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return new BudgetSettings(
            budget.MonthlyUsd,
            budget.DailyUsd,
            BudgetRules.TryParsePolicy(budget.Policy, out var policy) ? policy : BudgetPolicy.Warn,
            ParseDowngrades(budget.Downgrades),
            budget.UpdatedAt);
    }

    /// <summary>The pairs as the <c>downgrades</c> column stores them.</summary>
    public static string SerializeDowngrades(IReadOnlyList<ModelDowngrade> downgrades) => JsonSerializer.Serialize(downgrades, Json);

    public static IReadOnlyList<ModelDowngrade> ParseDowngrades(string json) =>
        JsonSerializer.Deserialize<List<ModelDowngrade>>(json, Json) ?? [];
}
