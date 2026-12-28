using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Errors;
using Pulse.Core.Evals;
using Pulse.Core.Ingest;
using Pulse.Core.Metrics;
using Pulse.Core.Pricing;
using Pulse.Core.Prompts;
using Pulse.Core.Replay;
using Pulse.Core.Retention;
using Pulse.Data.Evals;
using Pulse.Data.Partitions;

namespace Pulse.Data.Ingest;

/// <summary>
/// Stores accepted batches. In one transaction it binary-<c>COPY</c>s the spans into
/// a staging table, inserts them with <c>ON CONFLICT DO NOTHING … RETURNING</c>,
/// and upserts trace, per-minute model and hourly Privacy Shield rollup rows
/// computed <em>only from the rows that were actually inserted</em>. Writing the same batch twice therefore
/// changes nothing — no duplicate spans, no double-counted tokens or cost. The same
/// transaction checks the inserted model calls against their project's rule
/// evaluators and queues a sample of them for its judges (docs/decisions/0044),
/// so a call is checked, and queued, exactly once.
/// </summary>
public sealed partial class SpanBatchWriter(
    NpgsqlDataSource dataSource,
    PriceCatalog prices,
    EvaluatorCatalog evaluators,
    TraceDayAssigner assigner,
    PartitionManager partitions,
    TimeProvider time,
    ILogger<SpanBatchWriter> logger) : ISpanBatchWriter
{
    private const string StagingTable = "pulse_staging_spans";

    private const string SpanColumns =
        "project_id, retention_days, day, trace_id, span_id, parent_span_id, kind, name, started_at, ended_at, " +
        "duration_ms, status, error_message, provider, model, input_tokens, output_tokens, cost_usd, input, output, attributes, " +
        "cache_read_tokens, cache_write_tokens, cache_saved_usd, prompt_name, prompt_version, first_token_ms, error_fingerprint";

    public async Task<SpanWriteResult> WriteAsync(IReadOnlyList<IngestEnvelope> envelopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelopes);

        var assignments = await assigner.AssignAsync(
        [
            .. envelopes
                .SelectMany(e => e.Spans.Select(s => (e.ProjectId, s.TraceId, Proposed: new TraceAssignment(DayOf(e.ReceivedAt), e.RetentionDays))))
                .DistinctBy(t => (t.ProjectId, t.TraceId)),
        ]);
        var book = await prices.GetAsync(cancellationToken);
        var checks = await evaluators.GetAsync(cancellationToken);
        var today = DayOf(time.GetUtcNow());

        var rows = new List<SpanRow>();
        var traceInfo = new Dictionary<TraceKey, TraceInfo>();
        var received = 0;
        var expired = 0;
        foreach (var envelope in envelopes)
        {
            foreach (var span in envelope.Spans)
            {
                received++;
                var assignment = assignments[(envelope.ProjectId, span.TraceId)];
                if (assignment.Day < RetentionPolicy.OldestKeptDay(today, assignment.RetentionDays))
                {
                    expired++; // older than its retention allows; already gone from storage
                    continue;
                }

                // Guard against a far-future day from a skewed clock: keep it in an existing partition.
                var day = assignment.Day > today.AddDays(PartitionManager.DaysAhead) ? today : assignment.Day;
                var key = new TraceKey(envelope.ProjectId, span.TraceId, day, assignment.RetentionDays);
                // Cache counts travel as attributes (docs/decisions/0042); they change the price of part of the input.
                var cache = CacheUsage.From(span.Attributes, span.InputTokens);
                var price = book.Price(span.Provider, span.Model, span.InputTokens, span.OutputTokens, cache, span.StartedAt);
                // So does the time a streamed call took to its first token (docs/decisions/0054).
                var firstToken = span.Kind == SpanKind.Llm
                    ? FirstToken.From(span.Attributes, (span.EndedAt - span.StartedAt).TotalMilliseconds)
                    : null;
                // And the prompt the call ran with (docs/decisions/0048); a malformed one is left out.
                rows.Add(new SpanRow(
                    key, span, price?.Cost, cache, cache.IsEmpty ? null : price?.CacheSaved, PromptRef.From(span.Attributes), firstToken,
                    span.Status == SpanStatus.Error ? ErrorFingerprint.Of(span.Kind, span.Name, span.ErrorMessage) : null));
                if (span.Trace is { } trace)
                {
                    traceInfo[key] = traceInfo.TryGetValue(key, out var known) ? known.Merge(trace, span.EndedAt) : TraceInfo.From(trace, span.EndedAt);
                }
            }
        }

        if (rows.Count == 0)
        {
            return new SpanWriteResult(received, 0, expired);
        }

        await partitions.EnsureDailyPartitionsAsync(rows.Select(r => (r.Key.RetentionDays, r.Key.Day)), cancellationToken);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, $"CREATE TEMP TABLE {StagingTable} (LIKE spans INCLUDING DEFAULTS) ON COMMIT DROP", cancellationToken);
        await CopyAsync(connection, rows, cancellationToken);
        var inserted = await InsertAsync(connection, cancellationToken);

        var traces = IngestAggregator.Traces(inserted);
        await UpsertTracesAsync(connection, traces, traceInfo, cancellationToken);
        await UpsertRollupsAsync(connection, IngestAggregator.Rollups(inserted), cancellationToken);
        await UpsertPrivacyAsync(connection, IngestAggregator.Privacy(inserted), cancellationToken);
        await UpsertPromptsAsync(connection, IngestAggregator.Prompts(inserted), cancellationToken);
        var (results, queued) = Evaluate(inserted, rows, checks);
        await StoreResultsAsync(connection, transaction, results, cancellationToken);
        await QueueForJudgesAsync(connection, transaction, queued, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        LogWritten(logger, received, inserted.Count, expired);
        return new SpanWriteResult(received, inserted.Count, expired) { Traces = traces };
    }

    private static async Task CopyAsync(NpgsqlConnection connection, List<SpanRow> rows, CancellationToken cancellationToken)
    {
        await using var importer = await connection.BeginBinaryImportAsync(
            $"COPY {StagingTable} ({SpanColumns}) FROM STDIN (FORMAT BINARY)", cancellationToken);
        foreach (var (key, span, cost, cache, saved, prompt, firstToken, error) in rows)
        {
            await importer.StartRowAsync(cancellationToken);
            await importer.WriteAsync(key.ProjectId, NpgsqlDbType.Uuid, cancellationToken);
            await importer.WriteAsync(key.RetentionDays, NpgsqlDbType.Smallint, cancellationToken);
            await importer.WriteAsync(key.Day, NpgsqlDbType.Date, cancellationToken);
            await importer.WriteAsync(key.TraceId, NpgsqlDbType.Uuid, cancellationToken);
            await importer.WriteAsync(span.SpanId, NpgsqlDbType.Bigint, cancellationToken);
            await WriteNullableAsync(importer, span.ParentSpanId, NpgsqlDbType.Bigint, cancellationToken);
            await importer.WriteAsync((short)span.Kind, NpgsqlDbType.Smallint, cancellationToken);
            await importer.WriteAsync(span.Name, NpgsqlDbType.Text, cancellationToken);
            await importer.WriteAsync(span.StartedAt.UtcDateTime, NpgsqlDbType.TimestampTz, cancellationToken);
            await importer.WriteAsync(span.EndedAt.UtcDateTime, NpgsqlDbType.TimestampTz, cancellationToken);
            await importer.WriteAsync((span.EndedAt - span.StartedAt).TotalMilliseconds, NpgsqlDbType.Double, cancellationToken);
            await importer.WriteAsync((short)span.Status, NpgsqlDbType.Smallint, cancellationToken);
            await WriteNullableAsync(importer, span.ErrorMessage, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(importer, span.Provider, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(importer, span.Model, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(importer, span.InputTokens, NpgsqlDbType.Integer, cancellationToken);
            await WriteNullableAsync(importer, span.OutputTokens, NpgsqlDbType.Integer, cancellationToken);
            await WriteNullableAsync(importer, cost, NpgsqlDbType.Numeric, cancellationToken);
            await WriteNullableAsync(importer, span.Input?.GetRawText(), NpgsqlDbType.Jsonb, cancellationToken);
            await WriteNullableAsync(importer, span.Output?.GetRawText(), NpgsqlDbType.Jsonb, cancellationToken);
            await WriteNullableAsync(importer, span.Attributes?.GetRawText(), NpgsqlDbType.Jsonb, cancellationToken);
            await WriteNullableAsync(importer, cache.IsEmpty ? (int?)null : (int)cache.Read, NpgsqlDbType.Integer, cancellationToken);
            await WriteNullableAsync(importer, cache.IsEmpty ? (int?)null : (int)cache.Written, NpgsqlDbType.Integer, cancellationToken);
            await WriteNullableAsync(importer, saved, NpgsqlDbType.Numeric, cancellationToken);
            await WriteNullableAsync(importer, prompt?.Name, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(importer, prompt?.Version, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(importer, firstToken, NpgsqlDbType.Double, cancellationToken);
            await WriteNullableAsync(importer, error, NpgsqlDbType.Uuid, cancellationToken);
        }

        await importer.CompleteAsync(cancellationToken);
    }

    private static async Task<List<StoredSpan>> InsertAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        // Spans of a deleted project are dropped (docs/decisions/0037). Locking the project
        // rows FOR KEY SHARE until commit makes a concurrent delete wait for this batch,
        // so the purge that follows the delete sees every span this batch stored.
        await using var command = new NpgsqlCommand(
            $"""
            WITH live AS MATERIALIZED (
                SELECT id FROM projects
                WHERE id IN (SELECT DISTINCT project_id FROM {StagingTable})
                FOR KEY SHARE
            )
            INSERT INTO spans ({SpanColumns})
            SELECT {SpanColumns} FROM {StagingTable}
            WHERE project_id IN (SELECT id FROM live)
            ON CONFLICT DO NOTHING
            RETURNING project_id, retention_days, day, trace_id, span_id, kind, started_at, ended_at, duration_ms,
                      status, provider, model, input_tokens, output_tokens, cost_usd, name,
                      CASE WHEN jsonb_typeof(attributes) = 'object' THEN
                          (SELECT jsonb_object_agg(a.key, a.value) FROM jsonb_each(attributes) AS a
                           WHERE starts_with(a.key, '{PrivacyCounts.Prefix}'))
                      END,
                      cache_read_tokens, cache_write_tokens, cache_saved_usd, prompt_name, prompt_version, first_token_ms
            """,
            connection);

        var inserted = new List<StoredSpan>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inserted.Add(new StoredSpan(
                reader.GetGuid(0),
                reader.GetInt16(1),
                reader.GetFieldValue<DateOnly>(2),
                reader.GetGuid(3),
                reader.GetInt64(4),
                (SpanKind)reader.GetInt16(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.GetFieldValue<DateTimeOffset>(7),
                reader.GetDouble(8),
                (SpanStatus)reader.GetInt16(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetInt32(12),
                reader.IsDBNull(13) ? null : reader.GetInt32(13),
                reader.IsDBNull(14) ? null : reader.GetDecimal(14),
                reader.GetString(15),
                PrivacyCounts.Read(reader.IsDBNull(16) ? null : reader.GetString(16)),
                reader.IsDBNull(17) ? null : reader.GetInt32(17),
                reader.IsDBNull(18) ? null : reader.GetInt32(18),
                reader.IsDBNull(19) ? null : reader.GetDecimal(19),
                reader.IsDBNull(20) ? null : reader.GetString(20),
                reader.IsDBNull(21) ? null : reader.GetString(21),
                reader.IsDBNull(22) ? null : reader.GetDouble(22)));
        }

        return inserted;
    }

    /// <summary>
    /// The rule verdicts on the model calls this batch inserted, and the calls in
    /// a judge's sample that it may still grade today. A call without its reply is
    /// neither checked nor queued.
    /// </summary>
    private (List<EvalResultRow> Results, List<QueuedCall> Queued) Evaluate(List<StoredSpan> inserted, List<SpanRow> rows, EvaluatorSet checks)
    {
        var results = new List<EvalResultRow>();
        var queued = new List<QueuedCall>();
        if (checks.IsEmpty)
        {
            return (results, queued);
        }

        Dictionary<(Guid, Guid, long), IngestSpan>? calls = null;
        var now = time.GetUtcNow();
        foreach (var stored in inserted)
        {
            var applicable = checks.For(stored.ProjectId);
            var judges = checks.JudgesFor(stored.ProjectId);
            if ((applicable.Count == 0 && judges.Count == 0) || stored.Kind != SpanKind.Llm)
            {
                continue;
            }

            if (calls is null)
            {
                calls = [];
                foreach (var row in rows)
                {
                    if (row.Span.Kind == SpanKind.Llm)
                    {
                        calls.TryAdd((row.Key.ProjectId, row.Span.TraceId, row.Span.SpanId), row.Span);
                    }
                }
            }

            var span = calls[(stored.ProjectId, stored.TraceId, stored.SpanId)];
            foreach (var verdict in RuleChecks.Run(applicable, stored.Kind, stored.Name, stored.Model, span.Output, (id, error) => LogCheckFailed(logger, error, id)))
            {
                results.Add(new EvalResultRow(stored, verdict, now));
            }

            bool? replied = null;
            foreach (var judge in judges)
            {
                if (judge.Applies(stored.Kind, stored.Name, stored.Model)
                    && judge.Samples(stored.TraceId, stored.SpanId)
                    && (replied ??= ReplayPrompts.OutputText(span.Output) is not null)
                    && checks.TryQueue(judge.Id))
                {
                    queued.Add(new QueuedCall(stored, judge.Id));
                }
            }
        }

        return (results, queued);
    }

    /// <summary>
    /// Queues sampled calls for their judges behind a savepoint, like the verdicts:
    /// a queue that cannot be written costs the batch nothing. A judge removed
    /// since the catalog was read is skipped.
    /// </summary>
    private async Task QueueForJudgesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        List<QueuedCall> queued,
        CancellationToken cancellationToken)
    {
        if (queued.Count == 0)
        {
            return;
        }

        await transaction.SaveAsync("eval_queue", cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO eval_queue (evaluator_id, trace_id, span_id, project_id, retention_days, day, enqueued_at, next_attempt_at, attempts)
                SELECT q.evaluator, q.trace, q.span, q.project, q.retention, q.day, @now, @now, 0
                FROM unnest(@evaluators, @traces, @spans, @projects, @retention, @days) AS q (evaluator, trace, span, project, retention, day)
                JOIN evaluators e ON e.id = q.evaluator AND e.project_id = q.project
                ON CONFLICT DO NOTHING
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("now", time.GetUtcNow());
            command.Parameters.AddWithValue("evaluators", queued.Select(q => q.EvaluatorId).ToArray());
            command.Parameters.AddWithValue("traces", queued.Select(q => q.Span.TraceId).ToArray());
            command.Parameters.AddWithValue("spans", queued.Select(q => q.Span.SpanId).ToArray());
            command.Parameters.AddWithValue("projects", queued.Select(q => q.Span.ProjectId).ToArray());
            command.Parameters.AddWithValue("retention", queued.Select(q => q.Span.RetentionDays).ToArray());
            command.Parameters.AddWithValue("days", queued.Select(q => q.Span.Day).ToArray());
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.ReleaseAsync("eval_queue", cancellationToken);
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync("eval_queue", cancellationToken);
            LogQueueDropped(logger, exception, queued.Count);
        }
    }

    /// <summary>
    /// Stores the verdicts behind a savepoint: if they cannot be written, they are
    /// dropped and logged, and the batch's spans are stored anyway.
    /// </summary>
    private async Task StoreResultsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        List<EvalResultRow> results,
        CancellationToken cancellationToken)
    {
        if (results.Count == 0)
        {
            return;
        }

        await transaction.SaveAsync("eval_results", cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO eval_results (project_id, retention_days, day, evaluator_id, trace_id, span_id, span_name, model,
                                          started_at, passed, reason, evaluated_at, prompt_name, prompt_version)
                SELECT * FROM unnest(@projects, @retention, @days, @evaluators, @traces, @spans, @names, @models,
                                     @started, @passed, @reasons, @evaluated, @prompt_names, @prompt_versions)
                ON CONFLICT DO NOTHING
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("projects", results.Select(r => r.Span.ProjectId).ToArray());
            command.Parameters.AddWithValue("retention", results.Select(r => r.Span.RetentionDays).ToArray());
            command.Parameters.AddWithValue("days", results.Select(r => r.Span.Day).ToArray());
            command.Parameters.AddWithValue("evaluators", results.Select(r => r.Verdict.EvaluatorId).ToArray());
            command.Parameters.AddWithValue("traces", results.Select(r => r.Span.TraceId).ToArray());
            command.Parameters.AddWithValue("spans", results.Select(r => r.Span.SpanId).ToArray());
            command.Parameters.AddWithValue("names", results.Select(r => r.Span.Name).ToArray());
            command.Parameters.Add(new NpgsqlParameter("models", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = results.Select(r => r.Span.Model).ToArray() });
            command.Parameters.AddWithValue("started", results.Select(r => r.Span.StartedAt).ToArray());
            command.Parameters.AddWithValue("passed", results.Select(r => r.Verdict.Outcome.Passed).ToArray());
            command.Parameters.AddWithValue("reasons", results.Select(r => Shorten(r.Verdict.Outcome.Reason)).ToArray());
            command.Parameters.AddWithValue("evaluated", results.Select(r => r.EvaluatedAt).ToArray());
            command.Parameters.Add(Array("prompt_names", results.Select(r => r.Span.PromptName), NpgsqlDbType.Text));
            command.Parameters.Add(Array("prompt_versions", results.Select(r => r.Span.PromptVersion), NpgsqlDbType.Text));
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.ReleaseAsync("eval_results", cancellationToken);
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync("eval_results", cancellationToken);
            LogResultsDropped(logger, exception, results.Count);
        }

        static string Shorten(string reason) =>
            reason.Length <= EvalRules.MaxReasonLength ? reason : string.Concat(reason.AsSpan(0, EvalRules.MaxReasonLength - 1), "…");
    }

    private static async Task UpsertTracesAsync(
        NpgsqlConnection connection,
        IReadOnlyList<TraceIncrement> traces,
        Dictionary<TraceKey, TraceInfo> info,
        CancellationToken cancellationToken)
    {
        if (traces.Count == 0)
        {
            return;
        }

        TraceInfo Info(TraceKey key) => info.TryGetValue(key, out var found) ? found : TraceInfo.None;

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO traces (project_id, retention_days, day, trace_id, name, started_at, ended_at, status, user_ref,
                                session_ref, tags, metadata, span_count, error_count, input_tokens, output_tokens, total_cost_usd)
            SELECT t.project_id, t.retention_days, t.day, t.trace_id, t.name, t.started_at, t.ended_at, t.status, t.user_ref,
                   t.session_ref, ARRAY(SELECT jsonb_array_elements_text(t.tags)), t.metadata, t.span_count, t.error_count,
                   t.input_tokens, t.output_tokens, t.total_cost_usd
            FROM unnest(@project, @retention, @day, @trace, @name, @started, @ended, @status, @user_ref, @session_ref,
                        @tags, @metadata, @spans, @errors, @input, @output, @cost)
                 AS t(project_id, retention_days, day, trace_id, name, started_at, ended_at, status, user_ref, session_ref,
                      tags, metadata, span_count, error_count, input_tokens, output_tokens, total_cost_usd)
            ON CONFLICT (project_id, trace_id, day, retention_days) DO UPDATE SET
                name           = COALESCE(EXCLUDED.name, traces.name),
                started_at     = LEAST(traces.started_at, EXCLUDED.started_at),
                ended_at       = GREATEST(traces.ended_at, EXCLUDED.ended_at),
                status         = GREATEST(traces.status, EXCLUDED.status),
                user_ref       = COALESCE(EXCLUDED.user_ref, traces.user_ref),
                session_ref    = COALESCE(EXCLUDED.session_ref, traces.session_ref),
                tags           = (ARRAY(SELECT DISTINCT tag FROM unnest(traces.tags || EXCLUDED.tags) AS tag ORDER BY tag))[1:20],
                metadata       = CASE WHEN EXCLUDED.metadata IS NULL THEN traces.metadata
                                      WHEN traces.metadata IS NULL THEN EXCLUDED.metadata
                                      ELSE traces.metadata || EXCLUDED.metadata END,
                span_count     = traces.span_count + EXCLUDED.span_count,
                error_count    = traces.error_count + EXCLUDED.error_count,
                input_tokens   = traces.input_tokens + EXCLUDED.input_tokens,
                output_tokens  = traces.output_tokens + EXCLUDED.output_tokens,
                total_cost_usd = traces.total_cost_usd + EXCLUDED.total_cost_usd
            """,
            connection);

        command.Parameters.Add(Array("project", traces.Select(t => t.Key.ProjectId), NpgsqlDbType.Uuid));
        command.Parameters.Add(Array("retention", traces.Select(t => t.Key.RetentionDays), NpgsqlDbType.Smallint));
        command.Parameters.Add(Array("day", traces.Select(t => t.Key.Day), NpgsqlDbType.Date));
        command.Parameters.Add(Array("trace", traces.Select(t => t.Key.TraceId), NpgsqlDbType.Uuid));
        command.Parameters.Add(Array("name", traces.Select(t => Info(t.Key).Name), NpgsqlDbType.Text));
        command.Parameters.Add(Array("started", traces.Select(t => t.StartedAt.UtcDateTime), NpgsqlDbType.TimestampTz));
        command.Parameters.Add(Array("ended", traces.Select(t => t.EndedAt.UtcDateTime), NpgsqlDbType.TimestampTz));
        command.Parameters.Add(Array("status", traces.Select(t => (short)t.Status), NpgsqlDbType.Smallint));
        command.Parameters.Add(Array("user_ref", traces.Select(t => Info(t.Key).UserRef), NpgsqlDbType.Text));
        command.Parameters.Add(Array("session_ref", traces.Select(t => Info(t.Key).SessionRef), NpgsqlDbType.Text));
        command.Parameters.Add(Array("tags", traces.Select(t => JsonSerializer.Serialize(Info(t.Key).Tags)), NpgsqlDbType.Jsonb));
        command.Parameters.Add(Array("metadata", traces.Select(t => Info(t.Key).Metadata), NpgsqlDbType.Jsonb));
        command.Parameters.Add(Array("spans", traces.Select(t => t.SpanCount), NpgsqlDbType.Integer));
        command.Parameters.Add(Array("errors", traces.Select(t => t.ErrorCount), NpgsqlDbType.Integer));
        command.Parameters.Add(Array("input", traces.Select(t => t.InputTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("output", traces.Select(t => t.OutputTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("cost", traces.Select(t => t.CostUsd), NpgsqlDbType.Numeric));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertRollupsAsync(NpgsqlConnection connection, IReadOnlyList<RollupIncrement> rollups, CancellationToken cancellationToken)
    {
        if (rollups.Count == 0)
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO rollups_minute (project_id, bucket, provider, model, calls, errors, input_tokens, output_tokens,
                                        cost_usd, duration_ms_sum, latency_histogram,
                                        cache_read_tokens, cache_write_tokens, cache_saved_usd, first_token_histogram)
            SELECT r.project_id, r.bucket, r.provider, r.model, r.calls, r.errors, r.input_tokens, r.output_tokens,
                   r.cost_usd, r.duration_ms_sum, r.histogram::integer[],
                   r.cache_read_tokens, r.cache_write_tokens, r.cache_saved_usd, r.first_token_histogram::integer[]
            FROM unnest(@project, @bucket, @provider, @model, @calls, @errors, @input, @output, @cost, @duration, @histogram,
                        @cache_read, @cache_write, @cache_saved, @first_token)
                 AS r(project_id, bucket, provider, model, calls, errors, input_tokens, output_tokens, cost_usd,
                      duration_ms_sum, histogram, cache_read_tokens, cache_write_tokens, cache_saved_usd, first_token_histogram)
            ON CONFLICT (project_id, bucket, provider, model) DO UPDATE SET
                calls              = rollups_minute.calls + EXCLUDED.calls,
                errors             = rollups_minute.errors + EXCLUDED.errors,
                input_tokens       = rollups_minute.input_tokens + EXCLUDED.input_tokens,
                output_tokens      = rollups_minute.output_tokens + EXCLUDED.output_tokens,
                cost_usd           = rollups_minute.cost_usd + EXCLUDED.cost_usd,
                duration_ms_sum    = rollups_minute.duration_ms_sum + EXCLUDED.duration_ms_sum,
                latency_histogram  = pulse_merge_histograms(rollups_minute.latency_histogram, EXCLUDED.latency_histogram),
                cache_read_tokens  = rollups_minute.cache_read_tokens + EXCLUDED.cache_read_tokens,
                cache_write_tokens = rollups_minute.cache_write_tokens + EXCLUDED.cache_write_tokens,
                cache_saved_usd    = rollups_minute.cache_saved_usd + EXCLUDED.cache_saved_usd,
                -- Most models never stream or always do: skip the merge when there is nothing to add.
                first_token_histogram = CASE WHEN EXCLUDED.first_token_histogram = '{}' THEN rollups_minute.first_token_histogram
                                             ELSE pulse_merge_histograms(rollups_minute.first_token_histogram, EXCLUDED.first_token_histogram) END
            """,
            connection);

        command.Parameters.Add(Array("project", rollups.Select(r => r.Key.ProjectId), NpgsqlDbType.Uuid));
        command.Parameters.Add(Array("bucket", rollups.Select(r => r.Key.Bucket.UtcDateTime), NpgsqlDbType.TimestampTz));
        command.Parameters.Add(Array("provider", rollups.Select(r => r.Key.Provider), NpgsqlDbType.Text));
        command.Parameters.Add(Array("model", rollups.Select(r => r.Key.Model), NpgsqlDbType.Text));
        command.Parameters.Add(Array("calls", rollups.Select(r => r.Calls), NpgsqlDbType.Integer));
        command.Parameters.Add(Array("errors", rollups.Select(r => r.Errors), NpgsqlDbType.Integer));
        command.Parameters.Add(Array("input", rollups.Select(r => r.InputTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("output", rollups.Select(r => r.OutputTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("cost", rollups.Select(r => r.CostUsd), NpgsqlDbType.Numeric));
        command.Parameters.Add(Array("duration", rollups.Select(r => r.DurationMsSum), NpgsqlDbType.Double));
        command.Parameters.Add(Array("histogram", rollups.Select(r => ArrayText(r.LatencyHistogram)), NpgsqlDbType.Text));
        command.Parameters.Add(Array("cache_read", rollups.Select(r => r.CacheReadTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("cache_write", rollups.Select(r => r.CacheWriteTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("cache_saved", rollups.Select(r => r.CacheSavedUsd), NpgsqlDbType.Numeric));
        command.Parameters.Add(Array("first_token", rollups.Select(r => ArrayText(r.FirstTokenHistogram ?? [])), NpgsqlDbType.Text));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertPrivacyAsync(NpgsqlConnection connection, IReadOnlyList<PrivacyIncrement> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO privacy_rollups_hour (project_id, bucket, kind, span_name, masked, spans)
            SELECT * FROM unnest(@project, @bucket, @kind, @name, @masked, @spans)
            ON CONFLICT (project_id, bucket, kind, span_name) DO UPDATE SET
                masked = privacy_rollups_hour.masked + EXCLUDED.masked,
                spans  = privacy_rollups_hour.spans + EXCLUDED.spans
            """,
            connection);

        command.Parameters.Add(Array("project", rows.Select(r => r.Key.ProjectId), NpgsqlDbType.Uuid));
        command.Parameters.Add(Array("bucket", rows.Select(r => r.Key.Bucket.UtcDateTime), NpgsqlDbType.TimestampTz));
        command.Parameters.Add(Array("kind", rows.Select(r => r.Key.Kind), NpgsqlDbType.Text));
        command.Parameters.Add(Array("name", rows.Select(r => r.Key.SpanName), NpgsqlDbType.Text));
        command.Parameters.Add(Array("masked", rows.Select(r => r.Masked), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("spans", rows.Select(r => r.Spans), NpgsqlDbType.Integer));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertPromptsAsync(NpgsqlConnection connection, IReadOnlyList<PromptIncrement> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO prompt_rollups_hour (project_id, bucket, prompt_name, prompt_version, model, calls, priced_calls, errors,
                                             input_tokens, output_tokens, cost_usd, duration_ms_sum, latency_histogram)
            SELECT r.project_id, r.bucket, r.prompt_name, r.prompt_version, r.model, r.calls, r.priced_calls, r.errors,
                   r.input_tokens, r.output_tokens, r.cost_usd, r.duration_ms_sum, r.histogram::integer[]
            FROM unnest(@project, @bucket, @name, @version, @model, @calls, @priced, @errors, @input, @output, @cost, @duration, @histogram)
                 AS r(project_id, bucket, prompt_name, prompt_version, model, calls, priced_calls, errors,
                      input_tokens, output_tokens, cost_usd, duration_ms_sum, histogram)
            ON CONFLICT (project_id, bucket, prompt_name, prompt_version, model) DO UPDATE SET
                calls             = prompt_rollups_hour.calls + EXCLUDED.calls,
                priced_calls      = prompt_rollups_hour.priced_calls + EXCLUDED.priced_calls,
                errors            = prompt_rollups_hour.errors + EXCLUDED.errors,
                input_tokens      = prompt_rollups_hour.input_tokens + EXCLUDED.input_tokens,
                output_tokens     = prompt_rollups_hour.output_tokens + EXCLUDED.output_tokens,
                cost_usd          = prompt_rollups_hour.cost_usd + EXCLUDED.cost_usd,
                duration_ms_sum   = prompt_rollups_hour.duration_ms_sum + EXCLUDED.duration_ms_sum,
                latency_histogram = pulse_merge_histograms(prompt_rollups_hour.latency_histogram, EXCLUDED.latency_histogram)
            """,
            connection);

        command.Parameters.Add(Array("project", rows.Select(r => r.Key.ProjectId), NpgsqlDbType.Uuid));
        command.Parameters.Add(Array("bucket", rows.Select(r => r.Key.Bucket.UtcDateTime), NpgsqlDbType.TimestampTz));
        command.Parameters.Add(Array("name", rows.Select(r => r.Key.Name), NpgsqlDbType.Text));
        command.Parameters.Add(Array("version", rows.Select(r => r.Key.Version), NpgsqlDbType.Text));
        command.Parameters.Add(Array("model", rows.Select(r => r.Key.Model), NpgsqlDbType.Text));
        command.Parameters.Add(Array("calls", rows.Select(r => r.Calls), NpgsqlDbType.Integer));
        command.Parameters.Add(Array("priced", rows.Select(r => r.PricedCalls), NpgsqlDbType.Integer));
        command.Parameters.Add(Array("errors", rows.Select(r => r.Errors), NpgsqlDbType.Integer));
        command.Parameters.Add(Array("input", rows.Select(r => r.InputTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("output", rows.Select(r => r.OutputTokens), NpgsqlDbType.Bigint));
        command.Parameters.Add(Array("cost", rows.Select(r => r.CostUsd), NpgsqlDbType.Numeric));
        command.Parameters.Add(Array("duration", rows.Select(r => r.DurationMsSum), NpgsqlDbType.Double));
        command.Parameters.Add(Array("histogram", rows.Select(r => ArrayText(r.LatencyHistogram)), NpgsqlDbType.Text));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A histogram as a PostgreSQL array literal: an array parameter cannot hold arrays of different lengths.</summary>
    private static string ArrayText(IReadOnlyList<int> counts) =>
        "{" + string.Join(',', counts.Select(c => c.ToString(CultureInfo.InvariantCulture))) + "}";

    private static NpgsqlParameter Array<T>(string name, IEnumerable<T> values, NpgsqlDbType elementType) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values.ToArray() };

    private static async Task WriteNullableAsync<T>(NpgsqlBinaryImporter importer, T? value, NpgsqlDbType type, CancellationToken cancellationToken)
    {
        if (value is null)
        {
            await importer.WriteNullAsync(cancellationToken);
        }
        else
        {
            await importer.WriteAsync(value, type, cancellationToken);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // Fixed statement; the table name is a constant.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DateOnly DayOf(DateTimeOffset value) => DateOnly.FromDateTime(value.UtcDateTime);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stored batch: {Received} spans received, {Inserted} new, {Expired} past retention")]
    private static partial void LogWritten(ILogger logger, int received, int inserted, int expired);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Evaluator {EvaluatorId} failed on a model call; its result is dropped")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception, Guid evaluatorId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not store {Results} eval results; they are dropped and the spans are stored")]
    private static partial void LogResultsDropped(ILogger logger, Exception exception, int results);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not queue {Calls} calls for their judges; they are not graded and the spans are stored")]
    private static partial void LogQueueDropped(ILogger logger, Exception exception, int calls);

    private sealed record EvalResultRow(StoredSpan Span, RuleVerdict Verdict, DateTimeOffset EvaluatedAt);

    private sealed record QueuedCall(StoredSpan Span, Guid EvaluatorId);

    private sealed record SpanRow(TraceKey Key, IngestSpan Span, decimal? Cost, CacheUsage Cache, decimal? CacheSaved, PromptRef? Prompt, double? FirstTokenMs, Guid? Error);

    /// <summary>Trace-level fields gathered from a batch; the latest-ending span wins.</summary>
    private sealed record TraceInfo(string? Name, string? UserRef, string? SessionRef, IReadOnlyList<string> Tags, string? Metadata, DateTimeOffset SeenAt)
    {
        public static TraceInfo None { get; } = new(null, null, null, [], null, DateTimeOffset.MinValue);

        public static TraceInfo From(IngestTrace trace, DateTimeOffset seenAt) =>
            new(trace.Name, trace.UserRef, trace.SessionRef, trace.Tags, trace.Metadata?.GetRawText(), seenAt);

        public TraceInfo Merge(IngestTrace trace, DateTimeOffset seenAt)
        {
            var newer = seenAt >= SeenAt;
            return new TraceInfo(
                newer ? trace.Name ?? Name : Name ?? trace.Name,
                newer ? trace.UserRef ?? UserRef : UserRef ?? trace.UserRef,
                newer ? trace.SessionRef ?? SessionRef : SessionRef ?? trace.SessionRef,
                [.. Tags.Union(trace.Tags, StringComparer.Ordinal)],
                newer ? trace.Metadata?.GetRawText() ?? Metadata : Metadata ?? trace.Metadata?.GetRawText(),
                newer ? seenAt : SeenAt);
        }
    }
}

/// <summary>Stores accepted batches; implemented by <see cref="SpanBatchWriter"/>.</summary>
public interface ISpanBatchWriter
{
    /// <summary>Stores the envelopes in one transaction; idempotent.</summary>
    Task<SpanWriteResult> WriteAsync(IReadOnlyList<IngestEnvelope> envelopes, CancellationToken cancellationToken);
}

/// <summary>Outcome of one write.</summary>
/// <param name="Received">Spans in the batch.</param>
/// <param name="Inserted">Spans that were new (the rest were duplicates).</param>
/// <param name="Expired">Spans older than their project's retention, skipped.</param>
public sealed record SpanWriteResult(int Received, int Inserted, int Expired)
{
    /// <summary>What the inserted spans added to each trace, for the live stream (decision 0027).</summary>
    public IReadOnlyList<TraceIncrement> Traces { get; init; } = [];
}
