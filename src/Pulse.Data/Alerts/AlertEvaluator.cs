using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Alerts;

namespace Pulse.Data.Alerts;

/// <summary>
/// One evaluation round over every enabled rule (docs/decisions/0028). Rules
/// are claimed with <c>FOR UPDATE SKIP LOCKED</c>, so workers running rounds at
/// the same time share them and never evaluate one twice. A transition writes
/// the rule's new state, its event and the webhook to send in one transaction.
/// </summary>
public sealed partial class AlertEvaluator(NpgsqlDataSource dataSource, TimeProvider time, ILogger<AlertEvaluator> logger)
{
    /// <summary>Rules evaluated in one transaction; the rest wait for the next round, oldest first.</summary>
    public const int BatchSize = 200;

    /// <summary>A rule evaluated this recently is skipped, so two workers' rounds a few seconds apart do not repeat each other.</summary>
    private static readonly TimeSpan Fresh = AlertRules.EvaluateEvery - TimeSpan.FromSeconds(5);

    private const string RuleSavepoint = "alert_rule";

    private sealed record Claimed(
        Guid Id,
        Guid ProjectId,
        string ProjectName,
        string Name,
        AlertMetric Metric,
        AlertComparison Comparison,
        double Threshold,
        int WindowMinutes,
        AlertState State);

    /// <summary>Evaluates the rules that are due; returns how many changed state.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var rules = await ClaimAsync(connection, transaction, now, cancellationToken);
        var changed = 0;
        foreach (var rule in rules)
        {
            // A savepoint per rule: a rule the database refuses to save is skipped, not the whole round.
            await transaction.SaveAsync(RuleSavepoint, cancellationToken);
            try
            {
                var window = await WindowAsync(connection, transaction, rule.ProjectId, rule.WindowMinutes, now, cancellationToken);
                var decision = AlertRules.Evaluate(rule.State, new AlertCondition(rule.Metric, rule.Comparison, rule.Threshold, rule.WindowMinutes), window);
                await SaveAsync(connection, transaction, rule, decision, now, cancellationToken);
                await transaction.ReleaseAsync(RuleSavepoint, cancellationToken);
                if (decision.Transition != AlertTransition.None)
                {
                    changed++;
                    LogTransition(logger, rule.Id, decision.State, decision.Value);
                }
            }
            catch (PostgresException exception)
            {
                await transaction.RollbackAsync(RuleSavepoint, cancellationToken);
                LogRuleFailed(logger, rule.Id, exception);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    private static async Task<List<Claimed>> ClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT r.id, r.project_id, p.name, r.name, r.metric, r.comparison, r.threshold, r.window_minutes, r.state
            FROM alert_rules r
            JOIN projects p ON p.id = r.project_id
            WHERE r.enabled AND (r.evaluated_at IS NULL OR r.evaluated_at <= @fresh)
            ORDER BY r.evaluated_at NULLS FIRST, r.id
            LIMIT @limit
            FOR UPDATE OF r SKIP LOCKED
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("fresh", now - Fresh);
        command.Parameters.AddWithValue("limit", BatchSize);

        var rules = new List<Claimed>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // The table's check constraints keep these names valid; a row that is not is left alone.
            if (!AlertRules.TryParseMetric(reader.GetString(4), out var metric)
                || !AlertRules.TryParseComparison(reader.GetString(5), out var comparison)
                || !AlertRules.TryParseState(reader.GetString(8), out var state))
            {
                continue;
            }

            rules.Add(new Claimed(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                metric,
                comparison,
                reader.GetDouble(6),
                reader.GetInt32(7),
                state));
        }

        return rules;
    }

    /// <summary>The project's calls in the window's minutes, the current one included.</summary>
    internal static async Task<AlertWindow> WindowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid projectId,
        int windowMinutes,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var currentMinute = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(sum(calls), 0)::bigint, coalesce(sum(errors), 0)::bigint, coalesce(sum(cost_usd), 0), pulse_sum_histograms(latency_histogram)
            FROM rollups_minute
            WHERE project_id = @project AND bucket >= @from AND bucket <= @to
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("from", currentMinute.AddMinutes(-(windowMinutes - 1)));
        command.Parameters.AddWithValue("to", currentMinute);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var histogram = reader.IsDBNull(3) ? [] : reader.GetFieldValue<int[]>(3);
        return new AlertWindow(reader.GetInt64(0), reader.GetInt64(1), reader.GetDecimal(2), histogram);
    }

    private static async Task SaveAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Claimed rule,
        AlertDecision decision,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using (var update = new NpgsqlCommand(
            """
            UPDATE alert_rules
            SET state = @state,
                state_since = CASE WHEN state = @state THEN state_since ELSE @now END,
                last_value = @value,
                evaluated_at = @now
            WHERE id = @id
            """,
            connection,
            transaction))
        {
            update.Parameters.AddWithValue("state", AlertRules.Name(decision.State));
            update.Parameters.AddWithValue("now", now);
            update.Parameters.Add(new NpgsqlParameter("value", NpgsqlDbType.Double) { Value = (object?)decision.Value ?? DBNull.Value });
            update.Parameters.AddWithValue("id", rule.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        switch (decision.Transition)
        {
            case AlertTransition.Fired:
                {
                    var eventId = Guid.CreateVersion7(now);
                    await using (var open = new NpgsqlCommand(
                        """
                    INSERT INTO alert_events (id, rule_id, project_id, fired_at, fired_value)
                    VALUES (@id, @rule, @project, @now, @value)
                    """,
                        connection,
                        transaction))
                    {
                        open.Parameters.AddWithValue("id", eventId);
                        open.Parameters.AddWithValue("rule", rule.Id);
                        open.Parameters.AddWithValue("project", rule.ProjectId);
                        open.Parameters.AddWithValue("now", now);
                        open.Parameters.AddWithValue("value", decision.Value!.Value);
                        await open.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await QueueAsync(connection, transaction, rule, AlertDeliveryKind.Firing, eventId, decision.Value, now, null, now, cancellationToken);
                    break;
                }

            case AlertTransition.Resolved:
                {
                    Guid? eventId = null;
                    DateTimeOffset? firedAt = null;
                    await using (var close = new NpgsqlCommand(
                        """
                    UPDATE alert_events SET resolved_at = @now, resolved_value = @value
                    WHERE rule_id = @rule AND resolved_at IS NULL
                    RETURNING id, fired_at
                    """,
                        connection,
                        transaction))
                    {
                        close.Parameters.AddWithValue("now", now);
                        close.Parameters.Add(new NpgsqlParameter("value", NpgsqlDbType.Double) { Value = (object?)decision.Value ?? DBNull.Value });
                        close.Parameters.AddWithValue("rule", rule.Id);
                        await using var reader = await close.ExecuteReaderAsync(cancellationToken);
                        if (await reader.ReadAsync(cancellationToken))
                        {
                            eventId = reader.GetGuid(0);
                            firedAt = reader.GetFieldValue<DateTimeOffset>(1);
                        }
                    }

                    await QueueAsync(connection, transaction, rule, AlertDeliveryKind.Resolved, eventId, decision.Value, firedAt, now, now, cancellationToken);
                    break;
                }
        }
    }

    private static async Task QueueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Claimed rule,
        AlertDeliveryKind kind,
        Guid? eventId,
        double? value,
        DateTimeOffset? firedAt,
        DateTimeOffset? resolvedAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var deliveryId = Guid.CreateVersion7(now);
        var payload = AlertPayloads.Create(
            kind,
            deliveryId,
            now,
            new AlertPayloadProject(rule.ProjectId, rule.ProjectName),
            new AlertPayloadRule(rule.Id, rule.Name, AlertRules.Name(rule.Metric), AlertRules.Name(rule.Comparison), rule.Threshold, rule.WindowMinutes),
            value,
            firedAt,
            resolvedAt);
        await WebhookDeliveries.InsertAsync(connection, transaction, deliveryId, rule.Id, rule.ProjectId, eventId, kind, Encoding.UTF8.GetString(AlertPayloads.Serialize(payload)), now, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Alert rule {RuleId} is now {State} (value {Value})")]
    private static partial void LogTransition(ILogger logger, Guid ruleId, AlertState state, double? value);

    [LoggerMessage(Level = LogLevel.Error, Message = "Alert rule {RuleId} could not be saved; it is retried next round")]
    private static partial void LogRuleFailed(ILogger logger, Guid ruleId, Exception exception);
}
