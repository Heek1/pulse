using Npgsql;
using Pulse.Core.Budgets;

namespace Pulse.Data.Budgets;

/// <summary>
/// Reads a project's spend per hour from <c>rollups_minute</c> and evaluates its
/// budget (docs/decisions/0026). One query of at most about 45 days of hours.
/// </summary>
public sealed class BudgetEvaluator(NpgsqlDataSource dataSource)
{
    private const int CommandTimeoutSeconds = 15;

    /// <summary>Hours are aligned to whole UTC hours counted from this instant.</summary>
    private static readonly DateTime Origin = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<BudgetStatus> EvaluateAsync(
        Guid projectId, decimal? dailyLimitUsd, decimal? monthlyLimitUsd, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT date_bin('1 hour', bucket, @origin), sum(cost_usd)
            FROM rollups_minute
            WHERE project_id = @project AND bucket >= @from AND bucket < @to
            GROUP BY 1
            """);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("from", BudgetEvaluation.HistoryStart(now).UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("to", BudgetEvaluation.HistoryEnd(now).UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("origin", Origin));

        var hours = new List<HourlyCost>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var hour = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(0), DateTimeKind.Utc));
                hours.Add(new HourlyCost(hour, reader.GetDecimal(1)));
            }
        }

        return BudgetEvaluation.Evaluate(now, hours, dailyLimitUsd, monthlyLimitUsd);
    }
}
