using System.Text;
using System.Text.Json;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>
/// A session: the totals of its traces that started in the window asked for, from
/// its first trace's start to its last end. The user is that of its latest trace
/// that names one. <c>RatedUp</c> and <c>RatedDown</c> count the traces a person rated.
/// </summary>
public sealed record SessionSummary(
    string SessionRef,
    string? UserRef,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    long Traces,
    long ErrorTraces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long RatedUp,
    long RatedDown);

/// <summary>One page of sessions in the order asked for.</summary>
public sealed record SessionPage(IReadOnlyList<SessionSummary> Items, SessionCursor? Next);

/// <summary>Totals over every session a filter matches.</summary>
public sealed record SessionTotals(
    long Sessions, long ErrorSessions, long Traces, long InputTokens, long OutputTokens, decimal CostUsd);

/// <summary>One trace of a session, with the words that went in and came out when they could be read.</summary>
public sealed record SessionTurn(TraceSummary Trace, string? Asked, string? Answered);

/// <summary>A session and a page of its turns, oldest first.</summary>
public sealed record SessionTurns(SessionSummary Session, IReadOnlyList<SessionTurn> Turns, TraceCursor? Next);

/// <summary>
/// Reads sessions: the traces of a project that share a <c>session_ref</c>, grouped
/// when read (docs/decisions/0049). As in <see cref="TraceReader"/>, every query is
/// scoped to one project and bounded by storage days.
/// </summary>
public sealed class SessionReader(NpgsqlDataSource dataSource)
{
    public const int MaxPageSize = 100;

    /// <summary>Turns per page. Each reads up to four recorded contents of 32 KiB, so pages are small.</summary>
    public const int TurnPageSize = 50;

    private const int CommandTimeoutSeconds = 15;

    /// <summary>
    /// What a group of one session's rows in <c>traces t</c>, joined to their feedback <c>f</c>,
    /// adds up to. A trace stored on two days counts once.
    /// </summary>
    private const string Totals =
        """
        (array_agg(t.user_ref ORDER BY t.started_at DESC) FILTER (WHERE t.user_ref IS NOT NULL))[1] AS user_ref,
        min(t.started_at) AS started_at,
        max(coalesce(t.ended_at, t.started_at)) AS ended_at,
        count(DISTINCT t.trace_id) AS traces,
        count(DISTINCT t.trace_id) FILTER (WHERE t.status = @error_status) AS error_traces,
        sum(t.input_tokens)::bigint AS input_tokens,
        sum(t.output_tokens)::bigint AS output_tokens,
        sum(t.total_cost_usd) AS cost_usd,
        count(DISTINCT t.trace_id) FILTER (WHERE f.rating = 1) AS rated_up,
        count(DISTINCT t.trace_id) FILTER (WHERE f.rating = 0) AS rated_down
        """;

    public async Task<SessionPage> ListAsync(
        Guid projectId, SessionFilter filter, SessionOrder order, SessionCursor? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxPageSize);
        if (after is not null && order != SessionOrder.Recent)
        {
            throw new ArgumentException("Only the most recent first order has further pages.", nameof(after));
        }

        // One fixed fragment per order; nothing from the request is spliced in. Refs
        // are compared byte by byte, so pages do not depend on the database's locale.
        var orderBy = order switch
        {
            SessionOrder.Recent => "ended_at DESC, session_ref COLLATE \"C\" DESC",
            SessionOrder.Busiest => "traces DESC, ended_at DESC, session_ref COLLATE \"C\" DESC",
            SessionOrder.Costliest => "cost_usd DESC, ended_at DESC, session_ref COLLATE \"C\" DESC",
            _ => throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown order."),
        };

        await using var command = dataSource.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var sql = new StringBuilder();
        AppendSessions(sql, command, projectId, filter);
        sql.AppendLine("SELECT * FROM sessions");
        if (after is { } cursor)
        {
            sql.AppendLine("WHERE (ended_at, session_ref COLLATE \"C\") < (@after_ended, @after_ref)");
            command.Parameters.Add(new NpgsqlParameter<DateTime>("after_ended", cursor.EndedAt.UtcDateTime));
            command.Parameters.Add(new NpgsqlParameter<string>("after_ref", cursor.SessionRef));
        }

        // A list by latest activity reads one extra row to say whether there is a next page.
        var paged = order == SessionOrder.Recent;
        sql.Append("ORDER BY ").AppendLine(orderBy).Append("LIMIT @limit");
        command.Parameters.Add(new NpgsqlParameter<int>("limit", paged ? limit + 1 : limit));
        command.CommandText = sql.ToString();

        var items = new List<SessionSummary>(limit + 1);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(ReadSession(reader));
            }
        }

        if (!paged || items.Count <= limit)
        {
            return new SessionPage(items, null);
        }

        items.RemoveAt(limit);
        var last = items[^1];
        return new SessionPage(items, new SessionCursor(last.EndedAt, last.SessionRef));
    }

    /// <summary>Totals over every session the filter matches.</summary>
    public async Task<SessionTotals> SummarizeAsync(Guid projectId, SessionFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var command = dataSource.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var sql = new StringBuilder();
        AppendSessions(sql, command, projectId, filter);
        sql.Append(
            """
            SELECT count(*), count(*) FILTER (WHERE error_traces > 0), coalesce(sum(traces), 0)::bigint,
                   coalesce(sum(input_tokens), 0)::bigint, coalesce(sum(output_tokens), 0)::bigint, coalesce(sum(cost_usd), 0)
            FROM sessions
            """);
        command.CommandText = sql.ToString();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new SessionTotals(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetDecimal(5));
    }

    /// <summary>
    /// A session's totals over the window and a page of its traces, oldest first,
    /// or <c>null</c> when none of its traces started in the window.
    /// </summary>
    public async Task<SessionTurns?> ReadAsync(
        Guid projectId, string sessionRef, TimeWindow window, TraceCursor? after, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionRef);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var filter = new TraceFilter { Window = window, SessionRef = sessionRef };

        SessionSummary session;
        await using (var command = new NpgsqlCommand { Connection = connection, CommandTimeout = CommandTimeoutSeconds })
        {
            var sql = new StringBuilder($"SELECT t.session_ref, {Totals} FROM traces t {TraceReader.FeedbackJoin}\n");
            TraceReader.AppendWhere(sql, command, projectId, filter);
            sql.Append("GROUP BY t.session_ref");
            command.Parameters.Add(new NpgsqlParameter<short>("error_status", (short)SpanStatus.Error));
            command.CommandText = sql.ToString();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            session = ReadSession(reader);
        }

        var turns = new List<SessionTurn>(TurnPageSize + 1);
        await using (var command = new NpgsqlCommand { Connection = connection, CommandTimeout = CommandTimeoutSeconds })
        {
            var sql = new StringBuilder(
                $"""
                WITH page AS (
                    SELECT t.project_id, t.retention_days, t.day, {TraceReader.SummaryColumns}
                    FROM traces t

                """);
            TraceReader.AppendWhere(sql, command, projectId, filter);
            if (after is { } cursor)
            {
                sql.AppendLine("      AND (t.started_at, t.trace_id) > (@after_started, @after_trace)");
                command.Parameters.Add(new NpgsqlParameter<DateTime>("after_started", cursor.StartedAt.UtcDateTime));
                command.Parameters.Add(new NpgsqlParameter<Guid>("after_trace", cursor.TraceId));
            }

            sql.Append(
                $$"""
                    ORDER BY t.started_at, t.trace_id
                    LIMIT @limit
                )
                SELECT {{TraceReader.SummaryColumns}}, coalesce(m.models, '{}'),
                       root.input::text, root.output::text, first_call.input::text, last_call.output::text, {{TraceReader.FeedbackColumns}}
                FROM page t
                {{TraceReader.FeedbackJoin}}
                LEFT JOIN LATERAL (
                    SELECT array_agg(DISTINCT s.model ORDER BY s.model) AS models
                    FROM spans s
                    WHERE {{SpansOfTrace}} AND s.model IS NOT NULL
                ) m ON true
                LEFT JOIN LATERAL (
                    SELECT s.input, s.output
                    FROM spans s
                    WHERE {{SpansOfTrace}} AND s.parent_span_id IS NULL
                    ORDER BY s.started_at, s.span_id
                    LIMIT 1
                ) root ON true
                LEFT JOIN LATERAL (
                    SELECT s.input
                    FROM spans s
                    WHERE {{SpansOfTrace}} AND s.kind = @llm
                    ORDER BY s.started_at, s.span_id
                    LIMIT 1
                ) first_call ON true
                LEFT JOIN LATERAL (
                    SELECT CASE WHEN s.status <> @error_status THEN s.output END AS output
                    FROM spans s
                    WHERE {{SpansOfTrace}} AND s.kind = @llm
                    ORDER BY s.ended_at DESC, s.span_id DESC
                    LIMIT 1
                ) last_call ON true
                ORDER BY t.started_at, t.trace_id
                """);
            command.Parameters.Add(new NpgsqlParameter<int>("limit", TurnPageSize + 1));
            command.Parameters.Add(new NpgsqlParameter<short>("llm", (short)SpanKind.Llm));
            command.Parameters.Add(new NpgsqlParameter<short>("error_status", (short)SpanStatus.Error));
            command.CommandText = sql.ToString();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                turns.Add(new SessionTurn(
                    TraceReader.ReadSummary(reader, reader.GetFieldValue<string[]>(13)) with { Feedback = TraceReader.ReadFeedback(reader, 18) },
                    Text(reader, 14, TurnText.Asked) ?? Text(reader, 16, TurnText.Asked),
                    Text(reader, 15, TurnText.Answered) ?? Text(reader, 17, TurnText.Answered)));
            }
        }

        if (turns.Count <= TurnPageSize)
        {
            return new SessionTurns(session, turns, null);
        }

        turns.RemoveAt(TurnPageSize);
        var last = turns[^1].Trace;
        return new SessionTurns(session, turns, new TraceCursor(last.StartedAt, last.TraceId));
    }

    /// <summary>The spans of one row of <c>page t</c>, in the partition it is stored in.</summary>
    private const string SpansOfTrace =
        "s.project_id = t.project_id AND s.trace_id = t.trace_id AND s.day = t.day AND s.retention_days = t.retention_days";

    /// <summary>
    /// Appends <c>WITH sessions AS (…)</c>: the window's traces that have a session,
    /// grouped by it. Only fixed SQL is appended and every value is a parameter.
    /// </summary>
    private static void AppendSessions(StringBuilder sql, NpgsqlCommand command, Guid projectId, SessionFilter filter)
    {
        sql.AppendLine($"WITH sessions AS (SELECT t.session_ref, {Totals} FROM traces t {TraceReader.FeedbackJoin}");
        TraceReader.AppendWhere(sql, command, projectId, new TraceFilter { Window = filter.Window, UserRef = filter.UserRef });
        sql.AppendLine("      AND t.session_ref IS NOT NULL").AppendLine("    GROUP BY t.session_ref");
        command.Parameters.Add(new NpgsqlParameter<short>("error_status", (short)SpanStatus.Error));
        switch (filter.Status)
        {
            case SpanStatus.Error:
                sql.AppendLine("    HAVING bool_or(t.status = @error_status)");
                break;
            case SpanStatus.Ok:
                sql.AppendLine("    HAVING NOT bool_or(t.status = @error_status)");
                break;
        }

        sql.AppendLine(")");
    }

    private static SessionSummary ReadSession(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.GetFieldValue<DateTimeOffset>(2),
        reader.GetFieldValue<DateTimeOffset>(3),
        reader.GetInt64(4),
        reader.GetInt64(5),
        reader.GetInt64(6),
        reader.GetInt64(7),
        reader.GetDecimal(8),
        reader.GetInt64(9),
        reader.GetInt64(10));

    private static string? Text(NpgsqlDataReader reader, int ordinal, Func<JsonElement?, string?> read)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        using var content = JsonDocument.Parse(reader.GetString(ordinal));
        return read(content.RootElement);
    }
}
