using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Evals;
using Pulse.Core.Replay;
using Pulse.Data.Ingest;
using Pulse.Data.Replay;

namespace Pulse.Data.Evals;

/// <summary>
/// Grades the calls queued for judges (docs/decisions/0044). A worker claims due
/// calls with a lease, takes a slot of the judge's daily limit, and calls the
/// judge with the project's own key, outside any transaction. A verdict is
/// stored with the tokens and cost the call took. A rate limit, a timeout or an
/// outage gives the slot back and is tried again after 30 seconds, 2 and 10
/// minutes. A missing or rejected key, a refused request, or an answer that is
/// not a verdict is shown on the evaluator as its last error, and the call is
/// dropped.
/// </summary>
public sealed partial class JudgeGrader(
    NpgsqlDataSource dataSource,
    IEnumerable<IReplayClient> clients,
    ProviderKeyVault vault,
    PriceCatalog prices,
    IOptions<ReplayOptions> options,
    TimeProvider time,
    ILogger<JudgeGrader> logger)
{
    /// <summary>Calls claimed in one round; all of them are graded at the same time.</summary>
    public const int BatchSize = 4;

    /// <summary>Shown on the evaluator when the project has no key for the judge's provider.</summary>
    public const string KeyMissing = "key_missing";

    /// <summary>Shown on the evaluator when the project's key can no longer be decrypted.</summary>
    public const string KeyUnreadable = "key_unreadable";

    /// <summary>Shown on the evaluator when the judge answered, but not with a verdict.</summary>
    public const string NoVerdict = "no_verdict";

    /// <summary>The wait after each failed attempt; one more failure than there are delays gives up.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
    ];

    private readonly Dictionary<string, IReplayClient> _clients = clients.ToDictionary(c => c.Provider, StringComparer.Ordinal);

    public static int MaxAttempts => RetryDelays.Count + 1;

    /// <summary>How long a claimed call stays hidden from other workers: twice the longest a call may take, and at least 2 minutes.</summary>
    public TimeSpan Lease => TimeSpan.FromSeconds(Math.Max(120, 2 * options.Value.TimeoutSeconds));

    private sealed record Claimed(
        Guid EvaluatorId,
        Guid ProjectId,
        short RetentionDays,
        DateOnly Day,
        Guid TraceId,
        long SpanId,
        int Attempts,
        bool Active,
        string? Criterion,
        string? Provider,
        string? Model,
        int DailyLimit);

    private sealed record StoredCall(
        string Name, string? Model, DateTimeOffset StartedAt, ReplayPrompt? Conversation, string? Reply, string? PromptName, string? PromptVersion);

    /// <summary>Grades the calls that are due; returns how many were claimed.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var claimed = await ClaimAsync(time.GetUtcNow(), cancellationToken);
        await Parallel.ForEachAsync(
            claimed,
            new ParallelOptions { MaxDegreeOfParallelism = BatchSize, CancellationToken = cancellationToken },
            GradeAsync);
        return claimed.Count;
    }

    /// <summary>Whether another attempt may succeed where this one failed.</summary>
    public static bool IsRetried(ReplayFailure failure) => failure is
        ReplayFailure.RateLimited or ReplayFailure.ProviderError or ReplayFailure.Timeout or ReplayFailure.Network or ReplayFailure.Unreadable;

    private async Task<List<Claimed>> ClaimAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Attempts count claims, so a call that keeps a worker from finishing is dropped in the end too.
        await using var command = dataSource.CreateCommand(
            """
            WITH due AS (
                SELECT evaluator_id, trace_id, span_id FROM eval_queue
                WHERE next_attempt_at <= @now
                ORDER BY next_attempt_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE eval_queue q
            SET next_attempt_at = @lease, attempts = q.attempts + 1
            FROM due, evaluators e
            WHERE q.evaluator_id = due.evaluator_id AND q.trace_id = due.trace_id AND q.span_id = due.span_id
              AND e.id = q.evaluator_id
            RETURNING q.evaluator_id, q.project_id, q.retention_days, q.day, q.trace_id, q.span_id, q.attempts,
                      e.enabled AND e.kind = 'judge', e.criterion, e.judge_provider, e.judge_model, coalesce(e.daily_limit, 0)
            """);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("now", now));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("lease", now + Lease));
        command.Parameters.Add(new NpgsqlParameter<int>("limit", BatchSize));

        var claimed = new List<Claimed>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            claimed.Add(new Claimed(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt16(2),
                reader.GetFieldValue<DateOnly>(3),
                reader.GetGuid(4),
                reader.GetInt64(5),
                reader.GetInt32(6),
                reader.GetBoolean(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt32(11)));
        }

        return claimed;
    }

    private async ValueTask GradeAsync(Claimed item, CancellationToken cancellationToken)
    {
        try
        {
            await GradeOneAsync(item, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // One call's failure does not stop the others; this one waits out its lease.
            LogGradingFailed(logger, exception, item.EvaluatorId);
        }
    }

    private async Task GradeOneAsync(Claimed item, CancellationToken cancellationToken)
    {
        // Turned off, deleted, or tried too often since it was queued: dropped without a call.
        if (!item.Active
            || item.Attempts > MaxAttempts
            || item.Criterion is not { } criterion
            || item.Model is not { } model
            || item.Provider is not { } provider
            || !_clients.TryGetValue(provider, out var client))
        {
            await ApplyAsync(cancellationToken, Dequeue(item));
            return;
        }

        // The span is gone once its retention ran out.
        if (await ReadCallAsync(item, cancellationToken) is not { Reply: { } reply } call)
        {
            await ApplyAsync(cancellationToken, Dequeue(item));
            return;
        }

        var (apiKey, keyProblem) = await KeyAsync(item.ProjectId, provider, cancellationToken);
        if (apiKey is null)
        {
            LogCannotGrade(logger, item.EvaluatorId, keyProblem!);
            await ApplyAsync(cancellationToken, Dequeue(item), ShowError(item, keyProblem!, time.GetUtcNow()));
            return;
        }

        // Today's limit is spent: the call is not graded.
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (!await TakeSlotAsync(item, today, cancellationToken))
        {
            await ApplyAsync(cancellationToken, Dequeue(item));
            return;
        }

        var prompt = JudgePrompts.Build(criterion, call.Conversation, reply);
        var answer = await client.CallAsync(apiKey, model, prompt, JudgeRules.MaxAnswerTokens, cancellationToken);
        var now = time.GetUtcNow();
        if (answer.Succeeded)
        {
            var book = await prices.GetAsync(cancellationToken);
            var cost = book.Cost(provider, answer.Model ?? model, Clamp(answer.InputTokens), Clamp(answer.OutputTokens), now);
            var spent = AddUsage(item, today, answer, cost);
            if (JudgePrompts.TryReadAnswer(answer.Output, out var outcome))
            {
                await ApplyAsync(cancellationToken, StoreResult(item, call, outcome, now), spent, Dequeue(item), ClearError(item));
            }
            else
            {
                LogNoVerdict(logger, item.EvaluatorId, provider, model);
                await ApplyAsync(cancellationToken, spent, Dequeue(item), ShowError(item, NoVerdict, now));
            }

            return;
        }

        var failure = ReplayCall.Name(answer.Failure);
        var retried = IsRetried(answer.Failure) && item.Attempts < MaxAttempts;
        LogFailed(logger, item.EvaluatorId, provider, model, failure, item.Attempts, !retried);
        await ApplyAsync(
            cancellationToken,
            ReleaseSlot(item, today),
            retried ? Requeue(item, now + RetryDelays[item.Attempts - 1]) : Dequeue(item),
            retried ? null : ShowError(item, failure, now));
    }

    private async Task<StoredCall?> ReadCallAsync(Claimed item, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT name, model, started_at, input::text, output::text, prompt_name, prompt_version
            FROM spans
            WHERE project_id = @project AND retention_days = @retention AND day = @day AND trace_id = @trace AND span_id = @span
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", item.ProjectId));
        command.Parameters.Add(new NpgsqlParameter<short>("retention", item.RetentionDays));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("day", item.Day));
        command.Parameters.Add(new NpgsqlParameter<Guid>("trace", item.TraceId));
        command.Parameters.Add(new NpgsqlParameter<long>("span", item.SpanId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        JsonElement? Json(int ordinal)
        {
            if (reader.IsDBNull(ordinal))
            {
                return null;
            }

            using var document = JsonDocument.Parse(reader.GetString(ordinal));
            return document.RootElement.Clone();
        }

        return new StoredCall(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetFieldValue<DateTimeOffset>(2),
            ReplayPrompts.Read(Json(3)).Prompt,
            ReplayPrompts.OutputText(Json(4)),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    private async Task<(string? Key, string? Problem)> KeyAsync(Guid projectId, string provider, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT key_protected FROM provider_keys WHERE project_id = @project AND provider = @provider");
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<string>("provider", provider));
        if (await command.ExecuteScalarAsync(cancellationToken) is not string stored)
        {
            return (null, KeyMissing);
        }

        return vault.TryUnprotect(projectId, provider, stored, out var key) ? (key, null) : (null, KeyUnreadable);
    }

    /// <summary>Counts the call against today's limit before it is made; false when the limit is spent.</summary>
    private async Task<bool> TakeSlotAsync(Claimed item, DateOnly today, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO evaluator_usage AS u (evaluator_id, day, calls, input_tokens, output_tokens, cost_usd, unpriced)
            VALUES (@evaluator, @day, 1, 0, 0, 0, 0)
            ON CONFLICT (evaluator_id, day) DO UPDATE SET calls = u.calls + 1 WHERE u.calls < @limit
            RETURNING calls
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", item.EvaluatorId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("day", today));
        command.Parameters.Add(new NpgsqlParameter<int>("limit", item.DailyLimit));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>Runs the commands in one implicit transaction.</summary>
    private async Task ApplyAsync(CancellationToken cancellationToken, params NpgsqlBatchCommand?[] commands)
    {
        await using var batch = dataSource.CreateBatch();
        foreach (var command in commands)
        {
            if (command is not null)
            {
                batch.BatchCommands.Add(command);
            }
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    private static NpgsqlBatchCommand StoreResult(Claimed item, StoredCall call, EvalOutcome outcome, DateTimeOffset now)
    {
        var command = new NpgsqlBatchCommand(
            """
            INSERT INTO eval_results (project_id, retention_days, day, evaluator_id, trace_id, span_id, span_name, model,
                                      started_at, passed, reason, evaluated_at, prompt_name, prompt_version)
            VALUES (@project, @retention, @day, @evaluator, @trace, @span, @name, @model, @started, @passed, @reason, @now,
                    @prompt_name, @prompt_version)
            ON CONFLICT ON CONSTRAINT pk_eval_results
            DO UPDATE SET passed = excluded.passed, reason = excluded.reason, evaluated_at = excluded.evaluated_at
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", item.ProjectId));
        command.Parameters.Add(new NpgsqlParameter<short>("retention", item.RetentionDays));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("day", item.Day));
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", item.EvaluatorId));
        command.Parameters.Add(new NpgsqlParameter<Guid>("trace", item.TraceId));
        command.Parameters.Add(new NpgsqlParameter<long>("span", item.SpanId));
        command.Parameters.Add(new NpgsqlParameter<string>("name", call.Name));
        command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = (object?)call.Model ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("started", call.StartedAt));
        command.Parameters.Add(new NpgsqlParameter<bool>("passed", outcome.Passed));
        command.Parameters.Add(new NpgsqlParameter<string>("reason", outcome.Reason));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("now", now));
        command.Parameters.Add(new NpgsqlParameter("prompt_name", NpgsqlDbType.Text) { Value = (object?)call.PromptName ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("prompt_version", NpgsqlDbType.Text) { Value = (object?)call.PromptVersion ?? DBNull.Value });
        return command;
    }

    private static NpgsqlBatchCommand AddUsage(Claimed item, DateOnly today, ReplayCall answer, decimal? cost)
    {
        var command = new NpgsqlBatchCommand(
            """
            UPDATE evaluator_usage
            SET input_tokens = input_tokens + @input,
                output_tokens = output_tokens + @output,
                cost_usd = cost_usd + @cost,
                unpriced = unpriced + @unpriced
            WHERE evaluator_id = @evaluator AND day = @day
            """);
        command.Parameters.Add(new NpgsqlParameter<long>("input", Math.Max(0, answer.InputTokens ?? 0)));
        command.Parameters.Add(new NpgsqlParameter<long>("output", Math.Max(0, answer.OutputTokens ?? 0)));
        command.Parameters.Add(new NpgsqlParameter<decimal>("cost", cost ?? 0m));
        command.Parameters.Add(new NpgsqlParameter<int>("unpriced", cost is null ? 1 : 0));
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", item.EvaluatorId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("day", today));
        return command;
    }

    private static NpgsqlBatchCommand ReleaseSlot(Claimed item, DateOnly today)
    {
        var command = new NpgsqlBatchCommand(
            "UPDATE evaluator_usage SET calls = calls - 1 WHERE evaluator_id = @evaluator AND day = @day AND calls > 0");
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", item.EvaluatorId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("day", today));
        return command;
    }

    // The attempts check skips the write if another worker took the call over after the lease ran out.
    private static NpgsqlBatchCommand Dequeue(Claimed item) => QueueCommand(
        "DELETE FROM eval_queue WHERE evaluator_id = @evaluator AND trace_id = @trace AND span_id = @span AND attempts = @attempts", item);

    private static NpgsqlBatchCommand Requeue(Claimed item, DateTimeOffset next)
    {
        var command = QueueCommand(
            """
            UPDATE eval_queue SET next_attempt_at = @next
            WHERE evaluator_id = @evaluator AND trace_id = @trace AND span_id = @span AND attempts = @attempts
            """,
            item);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("next", next));
        return command;
    }

    private static NpgsqlBatchCommand QueueCommand(string sql, Claimed item)
    {
        var command = new NpgsqlBatchCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", item.EvaluatorId));
        command.Parameters.Add(new NpgsqlParameter<Guid>("trace", item.TraceId));
        command.Parameters.Add(new NpgsqlParameter<long>("span", item.SpanId));
        command.Parameters.Add(new NpgsqlParameter<int>("attempts", item.Attempts));
        return command;
    }

    private static NpgsqlBatchCommand ShowError(Claimed item, string error, DateTimeOffset now)
    {
        var command = new NpgsqlBatchCommand("UPDATE evaluators SET last_error = @error, last_error_at = @now WHERE id = @evaluator");
        command.Parameters.Add(new NpgsqlParameter<string>("error", error));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("now", now));
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", item.EvaluatorId));
        return command;
    }

    // A verdict means whatever stopped the judge before is fixed.
    private static NpgsqlBatchCommand ClearError(Claimed item)
    {
        var command = new NpgsqlBatchCommand(
            "UPDATE evaluators SET last_error = NULL, last_error_at = NULL WHERE id = @evaluator AND last_error IS NOT NULL");
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", item.EvaluatorId));
        return command;
    }

    private static int? Clamp(long? tokens) => tokens is { } value ? (int)Math.Clamp(value, 0, int.MaxValue) : null;

    // Evaluator, provider, model and outcome only: never the key, the prompt or the provider's own words.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Judge {EvaluatorId} on {Provider} {Model} failed ({Failure}) on attempt {Attempts}; given up: {GivenUp}")]
    private static partial void LogFailed(ILogger logger, Guid evaluatorId, string provider, string model, string failure, int attempts, bool givenUp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Judge {EvaluatorId} on {Provider} {Model} answered without a verdict")]
    private static partial void LogNoVerdict(ILogger logger, Guid evaluatorId, string provider, string model);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Judge {EvaluatorId} cannot grade: {Problem}")]
    private static partial void LogCannotGrade(ILogger logger, Guid evaluatorId, string problem);

    [LoggerMessage(Level = LogLevel.Error, Message = "Grading a call for judge {EvaluatorId} failed; it is tried again after its lease")]
    private static partial void LogGradingFailed(ILogger logger, Exception exception, Guid evaluatorId);
}
