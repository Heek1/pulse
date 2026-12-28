using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Budgets;
using Pulse.Core.Feedback;
using Pulse.Core.Ingest;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>What a person thought of a trace's answer (docs/decisions/0051).</summary>
public sealed record TraceRating(FeedbackRating Rating, string? Comment, DateTimeOffset RatedAt);

/// <summary>A trace row as lists show it.</summary>
public sealed record TraceSummary(
    Guid TraceId,
    string? Name,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    SpanStatus Status,
    string? UserRef,
    string? SessionRef,
    IReadOnlyList<string> Tags,
    int SpanCount,
    int ErrorCount,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    IReadOnlyList<string> Models,
    TraceRating? Feedback = null);

/// <summary>One page of traces in the order asked for.</summary>
public sealed record TracePage(IReadOnlyList<TraceSummary> Items, TraceCursor? Next);

/// <summary>
/// Totals over every trace a filter matches; the percentiles are of trace
/// durations in milliseconds, and <c>null</c> when nothing matched.
/// </summary>
public sealed record TraceTotals(
    long Traces, long ErrorTraces, long InputTokens, long OutputTokens, decimal CostUsd, double? P50Ms, double? P95Ms);

/// <summary>A span without its content.</summary>
public sealed record SpanSummary(
    long SpanId,
    long? ParentSpanId,
    SpanKind Kind,
    string Name,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    double DurationMs,
    SpanStatus Status,
    string? ErrorMessage,
    string? Provider,
    string? Model,
    int? InputTokens,
    int? OutputTokens,
    decimal? CostUsd,
    SpanGuard? Guard = null,
    int? CacheReadTokens = null,
    int? CacheWriteTokens = null,
    decimal? CacheSavedUsd = null,
    string? PromptName = null,
    string? PromptVersion = null,
    double? FirstTokenMs = null,
    Guid? Error = null);

/// <summary>A trace with its spans in waterfall order.</summary>
public sealed record TraceDetail(TraceSummary Trace, JsonElement? Metadata, IReadOnlyList<Placed<SpanSummary>> Spans, bool Truncated);

/// <summary>What a span carried: prompts, outputs and attributes.</summary>
public sealed record SpanContent(long SpanId, JsonElement? Input, JsonElement? Output, JsonElement? Attributes);

/// <summary>
/// Reads traces and spans for the dashboard. Every query is scoped to one
/// project and bounded by storage days, so PostgreSQL only touches the
/// partitions that can hold the answer (docs/decisions/0008, 0017).
/// </summary>
public sealed class TraceReader(NpgsqlDataSource dataSource)
{
    public const int MaxPageSize = 100;

    /// <summary>The most spans one trace response holds.</summary>
    public const int MaxSpans = 2000;

    /// <summary>Dashboard queries give up rather than hold a connection for long.</summary>
    private const int CommandTimeoutSeconds = 15;

    /// <summary>What <see cref="ReadSummary"/> reads, in its order.</summary>
    internal const string SummaryColumns =
        "t.trace_id, t.name, t.started_at, t.ended_at, t.status, t.user_ref, t.session_ref, t.tags, " +
        "t.span_count, t.error_count, t.input_tokens, t.output_tokens, t.total_cost_usd";

    /// <summary>Joins the feedback of <c>traces t</c>, or of a page of them.</summary>
    internal const string FeedbackJoin = "LEFT JOIN trace_feedback f ON f.project_id = t.project_id AND f.trace_id = t.trace_id";

    /// <summary>What <see cref="ReadFeedback"/> reads, in its order.</summary>
    internal const string FeedbackColumns = "f.rating, f.comment, f.rated_at";

    public async Task<TracePage> ListAsync(
        Guid projectId, TraceFilter filter, TraceOrder order, TraceCursor? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxPageSize);
        if (after is not null && order != TraceOrder.Newest)
        {
            throw new ArgumentException("Only the newest-first order has further pages.", nameof(after));
        }

        // One fixed fragment per order; nothing from the request is spliced in.
        var orderBy = order switch
        {
            TraceOrder.Newest => "t.started_at DESC, t.trace_id DESC",
            TraceOrder.Slowest => "t.ended_at - t.started_at DESC NULLS LAST, t.trace_id DESC",
            TraceOrder.Costliest => "t.total_cost_usd DESC, t.trace_id DESC",
            _ => throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown order."),
        };

        await using var command = dataSource.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var sql = new StringBuilder(
            $"""
            WITH page AS (
                SELECT t.project_id, t.retention_days, t.day, {SummaryColumns}
                FROM traces t

            """);
        AppendWhere(sql, command, projectId, filter);
        if (after is { } cursor)
        {
            sql.AppendLine("      AND (t.started_at, t.trace_id) < (@after_started, @after_trace)");
            command.Parameters.Add(new NpgsqlParameter<DateTime>("after_started", cursor.StartedAt.UtcDateTime));
            command.Parameters.Add(new NpgsqlParameter<Guid>("after_trace", cursor.TraceId));
        }

        // A newest-first list reads one extra row to say whether there is a next page.
        var paged = order == TraceOrder.Newest;
        sql.Append(
            $$"""
                ORDER BY {{orderBy}}
                LIMIT @limit
            )
            SELECT t.trace_id, t.name, t.started_at, t.ended_at, t.status, t.user_ref, t.session_ref, t.tags,
                   t.span_count, t.error_count, t.input_tokens, t.output_tokens, t.total_cost_usd,
                   coalesce(m.models, '{}'), {{FeedbackColumns}}
            FROM page t
            {{FeedbackJoin}}
            LEFT JOIN LATERAL (
                SELECT array_agg(DISTINCT s.model ORDER BY s.model) AS models
                FROM spans s
                WHERE s.project_id = t.project_id AND s.trace_id = t.trace_id
                  AND s.day = t.day AND s.retention_days = t.retention_days
                  AND s.model IS NOT NULL
            ) m ON true
            ORDER BY {{orderBy}}
            """);
        command.Parameters.Add(new NpgsqlParameter<int>("limit", paged ? limit + 1 : limit));
        command.CommandText = sql.ToString();

        var items = new List<TraceSummary>(limit + 1);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(ReadSummary(reader, reader.GetFieldValue<string[]>(13)) with { Feedback = ReadFeedback(reader, 14) });
            }
        }

        if (!paged || items.Count <= limit)
        {
            return new TracePage(items, null);
        }

        items.RemoveAt(limit);
        var last = items[^1];
        return new TracePage(items, new TraceCursor(last.StartedAt, last.TraceId));
    }

    /// <summary>
    /// Totals over every trace the filter matches: how many, how many failed,
    /// tokens, cost, and the median and p95 duration. A trace stored on two days
    /// counts once.
    /// </summary>
    public async Task<TraceTotals> SummarizeAsync(Guid projectId, TraceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var command = dataSource.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var sql = new StringBuilder(
            """
            SELECT count(DISTINCT t.trace_id),
                   count(DISTINCT t.trace_id) FILTER (WHERE t.status = @error_status),
                   coalesce(sum(t.input_tokens), 0)::bigint,
                   coalesce(sum(t.output_tokens), 0)::bigint,
                   coalesce(sum(t.total_cost_usd), 0),
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY (extract(epoch FROM t.ended_at - t.started_at) * 1000)::double precision),
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY (extract(epoch FROM t.ended_at - t.started_at) * 1000)::double precision)
            FROM traces t

            """);
        AppendWhere(sql, command, projectId, filter);
        command.Parameters.Add(new NpgsqlParameter<short>("error_status", (short)SpanStatus.Error));
        command.CommandText = sql.ToString();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new TraceTotals(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetDecimal(4),
            reader.IsDBNull(5) ? null : reader.GetDouble(5),
            reader.IsDBNull(6) ? null : reader.GetDouble(6));
    }

    /// <summary>
    /// One trace and its spans, or <c>null</c>. A trace is normally one row; spans
    /// that arrive more than two days after the first get a second row on a later
    /// storage day, and the rows are combined here.
    /// </summary>
    public async Task<TraceDetail?> GetAsync(Guid projectId, Guid traceId, StorageDays days, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        var rows = new List<(TraceSummary Summary, short Retention, DateOnly Day, string? Metadata)>();
        await using (var command = new NpgsqlCommand(
            $"""
            SELECT {SummaryColumns}, t.retention_days, t.day, t.metadata::text, {FeedbackColumns}
            FROM traces t
            {FeedbackJoin}
            WHERE t.project_id = @project AND t.trace_id = @trace AND t.day BETWEEN @first_day AND @last_day
            ORDER BY t.day
            """,
            connection))
        {
            command.CommandTimeout = CommandTimeoutSeconds;
            command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
            command.Parameters.Add(new NpgsqlParameter<Guid>("trace", traceId));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    ReadSummary(reader, []) with { Feedback = ReadFeedback(reader, 16) },
                    reader.GetInt16(13),
                    reader.GetFieldValue<DateOnly>(14),
                    reader.IsDBNull(15) ? null : reader.GetString(15)));
            }
        }

        if (rows.Count == 0)
        {
            return null;
        }

        var spans = new List<SpanSummary>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT span_id, parent_span_id, kind, name, started_at, ended_at, duration_ms, status, error_message,
                   provider, model, input_tokens, output_tokens, cost_usd,
                   attributes ->> @guardAction, attributes ->> @guardReason, attributes ->> @guardPeriod, attributes ->> @guardModel,
                   cache_read_tokens, cache_write_tokens, cache_saved_usd, prompt_name, prompt_version, first_token_ms, error_fingerprint
            FROM spans
            WHERE project_id = @project AND trace_id = @trace AND day = ANY(@days) AND retention_days = ANY(@retentions)
            ORDER BY started_at, span_id
            LIMIT @limit
            """,
            connection))
        {
            command.CommandTimeout = CommandTimeoutSeconds;
            command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
            command.Parameters.Add(new NpgsqlParameter<Guid>("trace", traceId));
            command.Parameters.Add(new NpgsqlParameter<DateOnly[]>("days", [.. rows.Select(r => r.Day).Distinct()]));
            command.Parameters.Add(new NpgsqlParameter<short[]>("retentions", [.. rows.Select(r => r.Retention).Distinct()]));
            command.Parameters.Add(new NpgsqlParameter<int>("limit", MaxSpans + 1));
            command.Parameters.Add(new NpgsqlParameter<string>("guardAction", SpanGuard.ActionAttribute));
            command.Parameters.Add(new NpgsqlParameter<string>("guardReason", SpanGuard.ReasonAttribute));
            command.Parameters.Add(new NpgsqlParameter<string>("guardPeriod", SpanGuard.PeriodAttribute));
            command.Parameters.Add(new NpgsqlParameter<string>("guardModel", SpanGuard.RequestedModelAttribute));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                spans.Add(ReadSpan(reader));
            }
        }

        var truncated = spans.Count > MaxSpans;
        if (truncated)
        {
            spans.RemoveAt(MaxSpans);
        }

        // A step that failed because one inside it did is not where its error started (docs/decisions/0055).
        var explained = spans.Where(s => s.Error is not null && s.ParentSpanId is not null).Select(s => s.ParentSpanId!.Value).ToHashSet();
        spans = [.. spans.Select(s => s.Error is not null && explained.Contains(s.SpanId) ? s with { Error = null } : s)];

        var models = spans.Where(s => s.Model is not null).Select(s => s.Model!).Distinct().Order(StringComparer.Ordinal).ToList();
        var trace = Combine([.. rows.Select(r => r.Summary)]) with { Models = models };
        var metadata = rows.Select(r => r.Metadata).LastOrDefault(m => m is not null);
        return new TraceDetail(
            trace,
            metadata is null ? null : ParseJson(metadata),
            SpanTree.Order(spans, s => s.SpanId, s => s.ParentSpanId, s => s.StartedAt),
            truncated);
    }

    /// <summary>The content of one span, or <c>null</c>.</summary>
    public async Task<SpanContent?> GetSpanContentAsync(
        Guid projectId, Guid traceId, long spanId, StorageDays days, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT input::text, output::text, attributes::text
            FROM spans
            WHERE project_id = @project AND trace_id = @trace AND span_id = @span AND day BETWEEN @first_day AND @last_day
            ORDER BY day
            LIMIT 1
            """);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<Guid>("trace", traceId));
        command.Parameters.Add(new NpgsqlParameter<long>("span", spanId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        JsonElement? Json(int ordinal) => reader.IsDBNull(ordinal) ? null : ParseJson(reader.GetString(ordinal));
        return new SpanContent(spanId, Json(0), Json(1), Json(2));
    }

    /// <summary>
    /// Appends the conditions of <paramref name="filter"/> on <c>traces t</c>, from
    /// <c>WHERE</c> on. Only fixed SQL fragments are appended and every value is a
    /// parameter; the storage days keep the scan to the window's partitions.
    /// </summary>
    internal static void AppendWhere(StringBuilder sql, NpgsqlCommand command, Guid projectId, TraceFilter filter)
    {
        var days = filter.Window.StorageDays;
        sql.AppendLine(
            """
                WHERE t.project_id = @project
                  AND t.day BETWEEN @first_day AND @last_day
                  AND t.started_at >= @from AND t.started_at < @to
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("from", filter.Window.From.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("to", filter.Window.To.UtcDateTime));

        if (filter.Status is { } status)
        {
            sql.AppendLine("      AND t.status = @status");
            command.Parameters.Add(new NpgsqlParameter<short>("status", (short)status));
        }

        if (filter.UserRef is { } userRef)
        {
            sql.AppendLine("      AND t.user_ref = @user_ref");
            command.Parameters.Add(new NpgsqlParameter<string>("user_ref", userRef));
        }

        if (filter.SessionRef is { } sessionRef)
        {
            sql.AppendLine("      AND t.session_ref = @session_ref");
            command.Parameters.Add(new NpgsqlParameter<string>("session_ref", sessionRef));
        }

        if (filter.Tags.Count > 0)
        {
            sql.AppendLine("      AND t.tags @> @tags");
            command.Parameters.Add(new NpgsqlParameter<string[]>("tags", [.. filter.Tags]) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        }

        if (filter.NameContains is { } name)
        {
            sql.AppendLine(@"      AND t.name ILIKE @name ESCAPE '\'");
            command.Parameters.Add(new NpgsqlParameter<string>("name", "%" + EscapeLike(name) + "%"));
        }

        if (filter.MinDuration is { } minDuration)
        {
            sql.AppendLine("      AND t.ended_at - t.started_at >= @min_duration");
            command.Parameters.Add(new NpgsqlParameter<TimeSpan>("min_duration", minDuration));
        }

        if (filter.MinCostUsd is { } minCost)
        {
            sql.AppendLine("      AND t.total_cost_usd >= @min_cost");
            command.Parameters.Add(new NpgsqlParameter<decimal>("min_cost", minCost));
        }

        if (filter.Feedback is { } feedback)
        {
            sql.AppendLine("      AND EXISTS (SELECT 1 FROM trace_feedback f WHERE f.project_id = t.project_id AND f.trace_id = t.trace_id");
            switch (feedback)
            {
                case FeedbackFilter.Up or FeedbackFilter.Down:
                    sql.AppendLine("            AND f.rating = @rating");
                    command.Parameters.Add(new NpgsqlParameter<short>(
                        "rating", (short)(feedback == FeedbackFilter.Up ? FeedbackRating.Up : FeedbackRating.Down)));
                    break;
                case FeedbackFilter.Commented:
                    sql.AppendLine("            AND f.comment IS NOT NULL");
                    break;
            }

            sql.AppendLine("      )");
        }

        // One span has to match all of these: "calls of this model made with this prompt".
        if (filter.Provider is not null || filter.Model is not null || filter.PromptName is not null)
        {
            sql.AppendLine(
                """
                      AND EXISTS (
                          SELECT 1 FROM spans s
                          WHERE s.project_id = t.project_id AND s.trace_id = t.trace_id
                            AND s.day = t.day AND s.retention_days = t.retention_days
                """);
            if (filter.Provider is { } provider)
            {
                sql.AppendLine("            AND s.provider = @provider");
                command.Parameters.Add(new NpgsqlParameter<string>("provider", provider));
            }

            if (filter.Model is { } model)
            {
                sql.AppendLine("            AND s.model = @model");
                command.Parameters.Add(new NpgsqlParameter<string>("model", model));
            }

            if (filter.PromptName is { } prompt)
            {
                sql.AppendLine("            AND s.prompt_name = @prompt_name");
                command.Parameters.Add(new NpgsqlParameter<string>("prompt_name", prompt));
                if (filter.PromptVersion is { } version)
                {
                    sql.AppendLine("            AND s.prompt_version = @prompt_version");
                    command.Parameters.Add(new NpgsqlParameter<string>("prompt_version", version));
                }
            }

            sql.AppendLine("      )");
        }
    }

    /// <summary>Escapes <c>\</c>, <c>%</c> and <c>_</c> for <c>LIKE … ESCAPE '\'</c>.</summary>
    public static string EscapeLike(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }

    internal static TraceSummary ReadSummary(NpgsqlDataReader reader, IReadOnlyList<string> models) => new(
        reader.GetGuid(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        Utc(reader.GetFieldValue<DateTime>(2)),
        reader.IsDBNull(3) ? null : Utc(reader.GetFieldValue<DateTime>(3)),
        (SpanStatus)reader.GetInt16(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.GetFieldValue<string[]>(7),
        reader.GetInt32(8),
        reader.GetInt32(9),
        reader.GetInt64(10),
        reader.GetInt64(11),
        reader.GetDecimal(12),
        models);

    /// <summary>The feedback at <paramref name="first"/>, or <c>null</c> for a trace nobody rated.</summary>
    internal static TraceRating? ReadFeedback(NpgsqlDataReader reader, int first) => reader.IsDBNull(first)
        ? null
        : new TraceRating((FeedbackRating)reader.GetInt16(first), Text(reader, first + 1), Utc(reader.GetFieldValue<DateTime>(first + 2)));

    private static SpanSummary ReadSpan(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.IsDBNull(1) ? null : reader.GetInt64(1),
        (SpanKind)reader.GetInt16(2),
        reader.GetString(3),
        Utc(reader.GetFieldValue<DateTime>(4)),
        Utc(reader.GetFieldValue<DateTime>(5)),
        reader.GetDouble(6),
        (SpanStatus)reader.GetInt16(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetInt32(11),
        reader.IsDBNull(12) ? null : reader.GetInt32(12),
        reader.IsDBNull(13) ? null : reader.GetDecimal(13),
        SpanGuard.Read(Text(reader, 14), Text(reader, 15), Text(reader, 16), Text(reader, 17)),
        reader.IsDBNull(18) ? null : reader.GetInt32(18),
        reader.IsDBNull(19) ? null : reader.GetInt32(19),
        reader.IsDBNull(20) ? null : reader.GetDecimal(20),
        Text(reader, 21),
        Text(reader, 22),
        reader.IsDBNull(23) ? null : reader.GetDouble(23),
        reader.IsDBNull(24) ? null : reader.GetGuid(24));

    private static string? Text(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>Combines the rows of one trace the way the worker combines batches.</summary>
    private static TraceSummary Combine(IReadOnlyList<TraceSummary> rows) =>
        rows.Count == 1
            ? rows[0]
            : rows[0] with
            {
                Name = rows.LastOrDefault(r => r.Name is not null)?.Name,
                StartedAt = rows.Min(r => r.StartedAt),
                EndedAt = rows.Max(r => r.EndedAt),
                Status = rows.Max(r => r.Status),
                UserRef = rows.LastOrDefault(r => r.UserRef is not null)?.UserRef,
                SessionRef = rows.LastOrDefault(r => r.SessionRef is not null)?.SessionRef,
                Tags = [.. rows.SelectMany(r => r.Tags).Distinct().Order(StringComparer.Ordinal)],
                SpanCount = rows.Sum(r => r.SpanCount),
                ErrorCount = rows.Sum(r => r.ErrorCount),
                InputTokens = rows.Sum(r => r.InputTokens),
                OutputTokens = rows.Sum(r => r.OutputTokens),
                CostUsd = rows.Sum(r => r.CostUsd),
            };

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
