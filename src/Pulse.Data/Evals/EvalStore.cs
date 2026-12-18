using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Evals;
using Pulse.Core.Query;

namespace Pulse.Data.Evals;

/// <summary>
/// A stored model call, with its reply, as a preview or a recent check reads it. The
/// prompt it ran with goes with its verdicts (docs/decisions/0048).
/// </summary>
public sealed record RecentCall(
    Guid TraceId,
    long SpanId,
    short RetentionDays,
    DateOnly Day,
    string Name,
    string? Model,
    DateTimeOffset StartedAt,
    JsonElement? Output,
    string? PromptName = null,
    string? PromptVersion = null);

/// <summary>One evaluator's result on one call.</summary>
public sealed record StoredEvalResult(
    Guid EvaluatorId, Guid TraceId, long SpanId, string SpanName, string? Model, DateTimeOffset StartedAt, bool Passed, string Reason, DateTimeOffset EvaluatedAt);

/// <summary>One evaluator's result on one span of a trace, under the evaluator's current name.</summary>
public sealed record SpanEval(long SpanId, Guid EvaluatorId, string Name, bool Passed, string Reason, DateTimeOffset EvaluatedAt);

/// <summary>Passes and checks of one evaluator, for one UTC day and one model.</summary>
public sealed record EvalTally(Guid EvaluatorId, DateOnly Day, string? Model, long Passed, long Checked);

/// <summary>
/// Reads and writes evaluation results for the API (docs/decisions/0044): the
/// recent calls a preview or a recent check runs on, the results it stores, and
/// the tallies and lists the dashboard shows. Every query is bounded by storage
/// days, so PostgreSQL reads only the partitions of its window.
/// </summary>
public sealed class EvalStore(NpgsqlDataSource dataSource)
{
    /// <summary>The most results a trace shows: as many as the spans it shows.</summary>
    public const int MaxTraceResults = 2000;

    /// <summary>Dashboard queries give up rather than hold a connection for long.</summary>
    private const int CommandTimeoutSeconds = 15;

    /// <summary>The most recent model calls since <paramref name="from"/> that match the filters, newest first.</summary>
    public async Task<IReadOnlyList<RecentCall>> RecentCallsAsync(
        Guid projectId, string? spanName, string? model, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken)
    {
        var days = StorageDays.Around(from, to);
        await using var command = dataSource.CreateCommand(
            """
            SELECT trace_id, span_id, retention_days, day, name, model, started_at, output::text, prompt_name, prompt_version
            FROM spans
            WHERE project_id = @project AND kind = 0
              AND day BETWEEN @first_day AND @last_day
              AND started_at >= @from AND started_at < @to
              AND (@span_name::text IS NULL OR name = @span_name)
              AND (@model::text IS NULL OR model = @model)
            ORDER BY started_at DESC, span_id DESC
            LIMIT @limit
            """);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("from", from));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("to", to));
        command.Parameters.Add(new NpgsqlParameter("span_name", NpgsqlDbType.Text) { Value = (object?)spanName ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = (object?)model ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<int>("limit", limit));

        var calls = new List<RecentCall>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            calls.Add(new RecentCall(
                reader.GetGuid(0),
                reader.GetInt64(1),
                reader.GetInt16(2),
                reader.GetFieldValue<DateOnly>(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : ParseJson(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return calls;
    }

    /// <summary>Stores one evaluator's verdicts, replacing any earlier result on the same call. Returns how many were written.</summary>
    public async Task<int> StoreAsync(
        Guid projectId, Guid evaluatorId, IReadOnlyList<(RecentCall Call, EvalOutcome Outcome)> results, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 0)
        {
            return 0;
        }

        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO eval_results (project_id, retention_days, day, evaluator_id, trace_id, span_id, span_name, model,
                                      started_at, passed, reason, evaluated_at, prompt_name, prompt_version)
            SELECT @project, r.retention, r.day, @evaluator, r.trace, r.span, r.name, r.model, r.started, r.passed, r.reason, @now,
                   r.prompt_name, r.prompt_version
            FROM unnest(@retention, @days, @traces, @spans, @names, @models, @started, @passed, @reasons, @prompt_names, @prompt_versions)
                 AS r (retention, day, trace, span, name, model, started, passed, reason, prompt_name, prompt_version)
            ON CONFLICT ON CONSTRAINT pk_eval_results
            DO UPDATE SET passed = excluded.passed, reason = excluded.reason, evaluated_at = excluded.evaluated_at
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", evaluatorId));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("now", now));
        command.Parameters.AddWithValue("retention", results.Select(r => r.Call.RetentionDays).ToArray());
        command.Parameters.AddWithValue("days", results.Select(r => r.Call.Day).ToArray());
        command.Parameters.AddWithValue("traces", results.Select(r => r.Call.TraceId).ToArray());
        command.Parameters.AddWithValue("spans", results.Select(r => r.Call.SpanId).ToArray());
        command.Parameters.AddWithValue("names", results.Select(r => r.Call.Name).ToArray());
        command.Parameters.Add(new NpgsqlParameter("models", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = results.Select(r => r.Call.Model).ToArray() });
        command.Parameters.AddWithValue("started", results.Select(r => r.Call.StartedAt).ToArray());
        command.Parameters.AddWithValue("passed", results.Select(r => r.Outcome.Passed).ToArray());
        command.Parameters.AddWithValue("reasons", results.Select(r => r.Outcome.Reason).ToArray());
        command.Parameters.Add(new NpgsqlParameter("prompt_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = results.Select(r => r.Call.PromptName).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("prompt_versions", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = results.Select(r => r.Call.PromptVersion).ToArray() });
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Passes and checks per evaluator, UTC day and model, for calls that started in the window.</summary>
    public async Task<IReadOnlyList<EvalTally>> TallyAsync(Guid projectId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var days = StorageDays.Around(from, to);
        await using var command = dataSource.CreateCommand(
            """
            SELECT evaluator_id, (started_at AT TIME ZONE 'UTC')::date, model, count(*) FILTER (WHERE passed), count(*)
            FROM eval_results
            WHERE project_id = @project
              AND day BETWEEN @first_day AND @last_day
              AND started_at >= @from AND started_at < @to
            GROUP BY 1, 2, 3
            ORDER BY 1, 2, 3
            """);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("from", from));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("to", to));

        var tallies = new List<EvalTally>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tallies.Add(new EvalTally(
                reader.GetGuid(0),
                reader.GetFieldValue<DateOnly>(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4)));
        }

        return tallies;
    }

    /// <summary>An evaluator's most recent results in the window, newest first; only failures when <paramref name="failedOnly"/>.</summary>
    public async Task<IReadOnlyList<StoredEvalResult>> ResultsAsync(
        Guid projectId, Guid evaluatorId, bool failedOnly, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken)
    {
        var days = StorageDays.Around(from, to);
        await using var command = dataSource.CreateCommand(
            """
            SELECT evaluator_id, trace_id, span_id, span_name, model, started_at, passed, reason, evaluated_at
            FROM eval_results
            WHERE project_id = @project AND evaluator_id = @evaluator
              AND day BETWEEN @first_day AND @last_day
              AND started_at >= @from AND started_at < @to
              AND (NOT @failed_only OR NOT passed)
            ORDER BY started_at DESC, span_id DESC
            LIMIT @limit
            """);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<Guid>("evaluator", evaluatorId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("from", from));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("to", to));
        command.Parameters.Add(new NpgsqlParameter<bool>("failed_only", failedOnly));
        command.Parameters.Add(new NpgsqlParameter<int>("limit", limit));

        var results = new List<StoredEvalResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new StoredEvalResult(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetBoolean(6),
                reader.GetString(7),
                reader.GetFieldValue<DateTimeOffset>(8)));
        }

        return results;
    }

    /// <summary>
    /// The results on a trace's spans, in the order the spans started and, per span,
    /// the order the evaluators were added. Results of removed evaluators are gone
    /// with them; the join only puts each result under its evaluator's name.
    /// </summary>
    public async Task<IReadOnlyList<SpanEval>> ForTraceAsync(Guid projectId, Guid traceId, StorageDays days, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT r.span_id, r.evaluator_id, e.name, r.passed, r.reason, r.evaluated_at
            FROM eval_results r
            JOIN evaluators e ON e.id = r.evaluator_id AND e.project_id = r.project_id
            WHERE r.project_id = @project AND r.trace_id = @trace AND r.day BETWEEN @first_day AND @last_day
            ORDER BY r.started_at, r.span_id, e.created_at, e.id
            LIMIT @limit
            """);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<Guid>("trace", traceId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        command.Parameters.Add(new NpgsqlParameter<int>("limit", MaxTraceResults));

        var results = new List<SpanEval>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SpanEval(
                reader.GetInt64(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return results;
    }

    private static JsonElement? ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
