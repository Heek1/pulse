using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Alerts;

namespace Pulse.Data.Alerts;

/// <summary>
/// The outbox of webhooks (docs/decisions/0028). Rows are written in the same
/// transaction as the change they announce; workers claim due rows with a
/// lease, send them outside any transaction, and record the outcome. A failed
/// attempt is retried after 30 seconds, 2, 10 and 30 minutes, then 2 hours;
/// the sixth failure gives up.
/// </summary>
public sealed partial class WebhookDeliveries(
    NpgsqlDataSource dataSource,
    WebhookSender sender,
    AlertSecrets secrets,
    TimeProvider time,
    ILogger<WebhookDeliveries> logger)
{
    /// <summary>Deliveries claimed in one round.</summary>
    public const int BatchSize = 10;

    /// <summary>Deliveries sent at the same time within a round.</summary>
    public const int Parallelism = 4;

    /// <summary>How long a claimed row stays hidden from other workers; far longer than a round can take.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>The wait after each failed attempt; one more failure than there are delays gives up.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
    ];

    public static int MaxAttempts => RetryDelays.Count + 1;

    private sealed record Claimed(Guid Id, AlertDeliveryKind Kind, string Body, int Attempts, string WebhookUrl, string SecretProtected);

    /// <summary>Adds a delivery that is due now; called inside the caller's transaction.</summary>
    internal static async Task InsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid id,
        Guid ruleId,
        Guid projectId,
        Guid? eventId,
        AlertDeliveryKind kind,
        string body,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO alert_deliveries (id, rule_id, project_id, event_id, kind, body, status, attempts, created_at, next_attempt_at)
            VALUES (@id, @rule, @project, @event, @kind, @body, 'pending', 0, @now, @now)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("rule", ruleId);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.Add(new NpgsqlParameter("event", NpgsqlDbType.Uuid) { Value = (object?)eventId ?? DBNull.Value });
        command.Parameters.AddWithValue("kind", AlertPayloads.Name(kind));
        command.Parameters.AddWithValue("body", body);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>When the attempt after <paramref name="failedAttempts"/> failures is due, or null to give up.</summary>
    public static DateTimeOffset? NextAttempt(int failedAttempts, DateTimeOffset now) =>
        failedAttempts >= 1 && failedAttempts <= RetryDelays.Count ? now + RetryDelays[failedAttempts - 1] : null;

    /// <summary>Sends the deliveries that are due; returns how many were attempted.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var claimed = await ClaimAsync(time.GetUtcNow(), cancellationToken);
        await Parallel.ForEachAsync(
            claimed,
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (delivery, token) =>
            {
                var result = await AttemptAsync(delivery, token);
                await RecordAsync(delivery, result, time.GetUtcNow(), token);
            });
        return claimed.Count;
    }

    private async Task<List<Claimed>> ClaimAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH due AS (
                SELECT id FROM alert_deliveries
                WHERE status = 'pending' AND next_attempt_at <= @now
                ORDER BY next_attempt_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE alert_deliveries d
            SET next_attempt_at = @lease
            FROM due, alert_rules r
            WHERE d.id = due.id AND r.id = d.rule_id
            RETURNING d.id, d.kind, d.body, d.attempts, r.webhook_url, r.secret_protected
            """);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("lease", now + Lease);
        command.Parameters.AddWithValue("limit", BatchSize);

        var claimed = new List<Claimed>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // The table's check constraint keeps the kind valid; a row that is not waits out its lease.
            if (!AlertPayloads.TryParseKind(reader.GetString(1), out var kind))
            {
                continue;
            }

            claimed.Add(new Claimed(reader.GetGuid(0), kind, reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5)));
        }

        return claimed;
    }

    private async Task<WebhookResult> AttemptAsync(Claimed delivery, CancellationToken cancellationToken)
    {
        if (!secrets.TryUnprotect(delivery.SecretProtected, out var secret))
        {
            return new WebhookResult(WebhookFailure.Secret, null);
        }

        return await sender.SendAsync(
            delivery.WebhookUrl,
            secret,
            delivery.Id,
            AlertPayloads.EventName(delivery.Kind),
            Encoding.UTF8.GetBytes(delivery.Body),
            cancellationToken);
    }

    private async Task RecordAsync(Claimed delivery, WebhookResult result, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var attempts = delivery.Attempts + 1;
        var next = result.Delivered ? null : NextAttempt(attempts, now);
        var status = result.Delivered ? "delivered" : next is null ? "failed" : "pending";

        // The attempts check skips the write if another worker took the row over after the lease ran out.
        await using var command = dataSource.CreateCommand(
            """
            UPDATE alert_deliveries
            SET status = @status,
                attempts = @attempts,
                next_attempt_at = @next,
                last_attempt_at = @now,
                last_status_code = @code,
                last_error = @error
            WHERE id = @id AND attempts = @previous
            """);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("attempts", attempts);
        command.Parameters.Add(new NpgsqlParameter("next", NpgsqlDbType.TimestampTz) { Value = (object?)next ?? DBNull.Value });
        command.Parameters.AddWithValue("now", now);
        command.Parameters.Add(new NpgsqlParameter("code", NpgsqlDbType.Integer) { Value = (object?)result.StatusCode ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text)
        {
            Value = result.Delivered ? DBNull.Value : (object)WebhookResult.Name(result.Failure),
        });
        command.Parameters.AddWithValue("id", delivery.Id);
        command.Parameters.AddWithValue("previous", delivery.Attempts);
        await command.ExecuteNonQueryAsync(cancellationToken);

        if (!result.Delivered)
        {
            LogFailed(logger, delivery.Id, WebhookResult.Name(result.Failure), result.StatusCode, attempts, next is null);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook delivery {DeliveryId} failed ({Reason}, status {StatusCode}) on attempt {Attempts}; given up: {GivenUp}")]
    private static partial void LogFailed(ILogger logger, Guid deliveryId, string reason, int? statusCode, int attempts, bool givenUp);
}
