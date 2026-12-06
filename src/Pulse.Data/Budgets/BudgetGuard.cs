using Microsoft.Extensions.Logging;
using Npgsql;
using Pulse.Core.Budgets;
using StackExchange.Redis;

namespace Pulse.Data.Budgets;

/// <summary>
/// Evaluates budgets and publishes the guard state the SDK acts on
/// (docs/decisions/0026): one project when its budget is saved, every project with
/// a budget on each worker round.
/// </summary>
public sealed partial class BudgetGuard(
    NpgsqlDataSource dataSource, BudgetEvaluator evaluator, GuardStateCache cache, TimeProvider time, ILogger<BudgetGuard> logger)
{
    /// <summary>Evaluates one project's budget and publishes its guard state.</summary>
    public async Task<BudgetStatus> RefreshAsync(Guid projectId, BudgetSettings budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var status = await evaluator.EvaluateAsync(projectId, budget.DailyUsd, budget.MonthlyUsd, time.GetUtcNow(), cancellationToken);
        await cache.WriteAsync(projectId, GuardState.From(budget.Policy, budget.Downgrades, status));
        return status;
    }

    /// <summary>
    /// Evaluates every budget. A project that fails is logged and skipped, so one
    /// bad row cannot keep the others' guard states from being refreshed.
    /// </summary>
    /// <returns>How many projects were refreshed.</returns>
    public async Task<int> RefreshAllAsync(CancellationToken cancellationToken)
    {
        var budgets = new List<Entities.Budget>();
        await using (var command = dataSource.CreateCommand(
            "SELECT project_id, monthly_usd, daily_usd, policy, downgrades::text, updated_at FROM budgets ORDER BY project_id"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                budgets.Add(new Entities.Budget
                {
                    ProjectId = reader.GetGuid(0),
                    MonthlyUsd = reader.IsDBNull(1) ? null : reader.GetDecimal(1),
                    DailyUsd = reader.IsDBNull(2) ? null : reader.GetDecimal(2),
                    Policy = reader.GetString(3),
                    Downgrades = reader.GetString(4),
                    UpdatedAt = reader.GetFieldValue<DateTimeOffset>(5),
                });
            }
        }

        var refreshed = 0;
        foreach (var budget in budgets)
        {
            try
            {
                await RefreshAsync(budget.ProjectId, BudgetSettings.From(budget), cancellationToken);
                refreshed++;
            }
            catch (Exception exception) when (exception is NpgsqlException or RedisException or System.Text.Json.JsonException)
            {
                LogRefreshFailed(logger, exception, budget.ProjectId);
            }
        }

        return refreshed;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh the budget guard of project {ProjectId}")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception, Guid projectId);
}
