using System.Globalization;
using System.Text;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Core.Query;
using Pulse.Core.Retention;

namespace Pulse.Data.Query;

/// <summary>
/// Failures that are the same error: how often it happened in the window, in how
/// many traces and to how many users, and one of them to look at. <c>FirstSeenAt</c>
/// is the first one still stored, which can be before the window. <c>Trend</c> counts
/// them over equal parts of the window.
/// </summary>
public sealed record ErrorGroup(
    Guid Fingerprint,
    SpanKind Kind,
    string Name,
    string? Message,
    long Errors,
    long Traces,
    long Users,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    IReadOnlyList<string> Models,
    IReadOnlyList<int> Trend,
    Guid LatestTraceId,
    long LatestSpanId);

/// <summary>How many errors happened in one step of the series.</summary>
public sealed record ErrorPoint(DateTimeOffset At, long Errors);

/// <summary>
/// The errors of a window. <c>Groups</c> counts every different one and <c>NewGroups</c>
/// those first seen in it; <c>Items</c> holds the top of them.
/// </summary>
public sealed record ErrorReport(
    TimeWindow Window,
    MetricsInterval Interval,
    long Errors,
    long Traces,
    long Users,
    long Groups,
    long NewGroups,
    IReadOnlyList<ErrorPoint> Series,
    IReadOnlyList<ErrorGroup> Items);

/// <summary>One time an error happened.</summary>
public sealed record ErrorOccurrence(
    Guid TraceId, long SpanId, DateTimeOffset StartedAt, string? Message, string? Model, string? TraceName, string? UserRef);

/// <summary>
/// Reads errors: failed spans that share a fingerprint, grouped when read
/// (docs/decisions/0055). A failure is counted where it started: a step that failed
/// because a step inside it did is left out. As in <see cref="TraceReader"/>, every
/// query is scoped to one project and bounded by storage days.
/// </summary>
public sealed class ErrorReader(NpgsqlDataSource dataSource)
{
    public const int MaxPageSize = 100;

    /// <summary>How many parts of the window a group's trend counts.</summary>
    public const int TrendParts = 24;

    /// <summary>The most different models named for one error.</summary>
    public const int MaxModels = 5;

    private const int CommandTimeoutSeconds = 15;

    /// <summary>
    /// How long after the window a failure is still looked at to tell whether it
    /// caused one inside the window. A step never starts before the one it is in.
    /// </summary>
    private static readonly TimeSpan Slack = TimeSpan.FromHours(1);

    /// <summary>Buckets are aligned to whole UTC days counted from this instant.</summary>
    private static readonly DateTime Origin = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The window's errors: totals, a series, and the top <paramref name="limit"/> of them.</summary>
    public async Task<ErrorReport> ReadAsync(
        Guid projectId, ErrorFilter filter, ErrorOrder order, MetricsInterval interval, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(interval);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxPageSize);

        // One fixed fragment per order; nothing from the request is spliced in.
        var orderBy = order switch
        {
            ErrorOrder.Frequent => "errors DESC, last_seen_at DESC, error_fingerprint",
            ErrorOrder.Newest => "first_seen_at DESC, errors DESC, error_fingerprint",
            ErrorOrder.Recent => "last_seen_at DESC, errors DESC, error_fingerprint",
            _ => throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown order."),
        };

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var (groups, newGroups, items) = await GroupsAsync(connection, projectId, filter, orderBy, limit, cancellationToken);
        if (groups == 0)
        {
            return new ErrorReport(filter.Window, interval, 0, 0, 0, 0, 0, [], []);
        }

        var trends = await TrendsAsync(connection, projectId, filter, [.. items.Select(g => g.Fingerprint)], cancellationToken);
        var (errors, traces, users, series) = await TotalsAsync(connection, projectId, filter, interval, cancellationToken);
        return new ErrorReport(
            filter.Window, interval, errors, traces, users, groups, newGroups, series,
            [.. items.Select(g => g with { Trend = trends[g.Fingerprint] })]);
    }

    /// <summary>The latest times the filter's errors happened, newest first.</summary>
    public async Task<IReadOnlyList<ErrorOccurrence>> OccurrencesAsync(
        Guid projectId, ErrorFilter filter, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxPageSize);

        await using var command = dataSource.CreateCommand();
        var sql = new StringBuilder();
        AppendOrigins(sql, command, projectId, filter);
        sql.Append(
            """
            , latest AS (SELECT * FROM origins ORDER BY started_at DESC, span_id DESC LIMIT @limit)
            SELECT o.trace_id, o.span_id, o.started_at, s.error_message, o.model, t.name, t.user_ref
            FROM latest o
            JOIN spans s ON s.project_id = @project AND s.trace_id = o.trace_id AND s.span_id = o.span_id
                AND s.day = o.day AND s.retention_days = o.retention_days
            JOIN traces t ON t.project_id = @project AND t.trace_id = o.trace_id
                AND t.day = o.day AND t.retention_days = o.retention_days
            ORDER BY o.started_at DESC, o.span_id DESC
            """);
        command.Parameters.Add(new NpgsqlParameter<int>("limit", limit));
        command.CommandText = sql.ToString();

        var occurrences = new List<ErrorOccurrence>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            occurrences.Add(new ErrorOccurrence(
                reader.GetGuid(0),
                reader.GetInt64(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                Text(reader, 3),
                Text(reader, 4),
                Text(reader, 5),
                Text(reader, 6)));
        }

        return occurrences;
    }

    private static async Task<(long Groups, long NewGroups, List<ErrorGroup> Items)> GroupsAsync(
        NpgsqlConnection connection, Guid projectId, ErrorFilter filter, string orderBy, int limit, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder();
        AppendOrigins(sql, command, projectId, filter);

        // An error's first time is looked up in the index over everything stored, one group at a time.
        sql.Append(
            $"""
            , grouped AS (
                SELECT o.error_fingerprint,
                       count(*) AS errors,
                       count(DISTINCT o.trace_id) AS traces,
                       count(DISTINCT t.user_ref) AS users,
                       max(o.started_at) AS last_seen_at,
                       (array_agg(DISTINCT o.model) FILTER (WHERE o.model IS NOT NULL))[1:{MaxModels.ToString(CultureInfo.InvariantCulture)}] AS models,
                       (array_agg(o.trace_id ORDER BY o.started_at DESC, o.span_id DESC))[1] AS trace_id,
                       (array_agg(o.span_id ORDER BY o.started_at DESC, o.span_id DESC))[1] AS span_id,
                       (array_agg(o.day ORDER BY o.started_at DESC, o.span_id DESC))[1] AS day,
                       (array_agg(o.retention_days ORDER BY o.started_at DESC, o.span_id DESC))[1] AS retention_days
                FROM origins o
                JOIN traces t ON t.project_id = @project AND t.trace_id = o.trace_id
                    AND t.day = o.day AND t.retention_days = o.retention_days
                GROUP BY o.error_fingerprint
            ), dated AS (
                SELECT g.*,
                       (SELECT min(s.started_at) FROM spans s
                        WHERE s.project_id = @project AND s.error_fingerprint = g.error_fingerprint
                          AND s.day BETWEEN @oldest_day AND @last_day) AS first_seen_at
                FROM grouped g
            ), ranked AS (
                SELECT d.*, count(*) OVER () AS total, count(*) FILTER (WHERE d.first_seen_at >= @from) OVER () AS fresh
                FROM dated d
                ORDER BY {orderBy}
                LIMIT @limit
            )
            SELECT r.total, r.fresh, r.error_fingerprint, s.kind, s.name, s.error_message, r.errors, r.traces, r.users,
                   r.first_seen_at, r.last_seen_at, r.models, r.trace_id, r.span_id
            FROM ranked r
            JOIN spans s ON s.project_id = @project AND s.trace_id = r.trace_id AND s.span_id = r.span_id
                AND s.day = r.day AND s.retention_days = r.retention_days
            ORDER BY {orderBy}
            """);
        command.Parameters.Add(new NpgsqlParameter<DateOnly>(
            "oldest_day", filter.Window.StorageDays.First.AddDays(-RetentionPolicy.AllowedDays.Max())));
        command.Parameters.Add(new NpgsqlParameter<int>("limit", limit));
        command.CommandText = sql.ToString();

        long groups = 0, newGroups = 0;
        var items = new List<ErrorGroup>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            (groups, newGroups) = (reader.GetInt64(0), reader.GetInt64(1));
            items.Add(new ErrorGroup(
                reader.GetGuid(2),
                (SpanKind)reader.GetInt16(3),
                reader.GetString(4),
                Text(reader, 5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.GetFieldValue<DateTimeOffset>(9),
                reader.GetFieldValue<DateTimeOffset>(10),
                reader.IsDBNull(11) ? [] : reader.GetFieldValue<string[]>(11),
                [],
                reader.GetGuid(12),
                reader.GetInt64(13)));
        }

        return (groups, newGroups, items);
    }

    private static async Task<Dictionary<Guid, int[]>> TrendsAsync(
        NpgsqlConnection connection, Guid projectId, ErrorFilter filter, Guid[] fingerprints, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder();
        AppendOrigins(sql, command, projectId, filter);
        sql.Append(
            """
            SELECT error_fingerprint,
                   least(floor(extract(epoch FROM started_at - @from) / extract(epoch FROM @to - @from) * @parts), @parts - 1)::integer AS part,
                   count(*)::integer
            FROM origins
            WHERE error_fingerprint = ANY(@listed)
            GROUP BY 1, 2
            """);
        command.Parameters.Add(new NpgsqlParameter<int>("parts", TrendParts));
        command.Parameters.Add(new NpgsqlParameter<Guid[]>("listed", fingerprints));
        command.CommandText = sql.ToString();

        var trends = fingerprints.ToDictionary(f => f, _ => new int[TrendParts]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            trends[reader.GetGuid(0)][reader.GetInt32(1)] = reader.GetInt32(2);
        }

        return trends;
    }

    private static async Task<(long Errors, long Traces, long Users, List<ErrorPoint> Series)> TotalsAsync(
        NpgsqlConnection connection, Guid projectId, ErrorFilter filter, MetricsInterval interval, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder();
        AppendOrigins(sql, command, projectId, filter);
        sql.Append(
            """
            , placed AS (
                SELECT date_bin(@step, o.started_at, @origin) AS at, o.trace_id, t.user_ref
                FROM origins o
                JOIN traces t ON t.project_id = @project AND t.trace_id = o.trace_id
                    AND t.day = o.day AND t.retention_days = o.retention_days
            )
            SELECT at, count(*), count(DISTINCT trace_id), count(DISTINCT user_ref)
            FROM placed
            GROUP BY GROUPING SETS ((at), ())
            ORDER BY at NULLS FIRST
            """);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("step", interval.Step));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("origin", Origin));
        command.CommandText = sql.ToString();

        (long Errors, long Traces, long Users) totals = default;
        var series = new List<ErrorPoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0))
            {
                totals = (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
            }
            else
            {
                series.Add(new ErrorPoint(reader.GetFieldValue<DateTimeOffset>(0), reader.GetInt64(1)));
            }
        }

        return (totals.Errors, totals.Traces, totals.Users, series);
    }

    /// <summary>
    /// Appends <c>WITH failed AS (…), origins AS (…)</c>: the failures of the window that
    /// no failure inside them explains. Only fixed SQL is appended and every value is a
    /// parameter. The filter applies to the origins, so a step stays left out when what
    /// failed inside it is of another kind.
    /// </summary>
    private static void AppendOrigins(StringBuilder sql, NpgsqlCommand command, Guid projectId, ErrorFilter filter)
    {
        command.CommandTimeout = CommandTimeoutSeconds;
        var days = filter.Window.StorageDays;
        sql.AppendLine(
            """
            WITH failed AS MATERIALIZED (
                SELECT s.trace_id, s.span_id, s.parent_span_id, s.day, s.retention_days, s.started_at, s.kind, s.model, s.error_fingerprint
                FROM spans s
                WHERE s.project_id = @project
                  AND s.day BETWEEN @first_day AND @last_day
                  AND s.error_fingerprint IS NOT NULL
                  AND s.started_at >= @from AND s.started_at < @causes_to
            ), origins AS (
                SELECT f.*
                FROM failed f
                WHERE f.started_at < @to
                  AND NOT EXISTS (SELECT 1 FROM failed c WHERE c.trace_id = f.trace_id AND c.parent_span_id = f.span_id)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("from", filter.Window.From.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("to", filter.Window.To.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("causes_to", (filter.Window.To + Slack).UtcDateTime));

        if (filter.Kind is { } kind)
        {
            sql.AppendLine("      AND f.kind = @kind");
            command.Parameters.Add(new NpgsqlParameter<short>("kind", (short)kind));
        }

        if (filter.Model is { } model)
        {
            sql.AppendLine("      AND f.model = @model");
            command.Parameters.Add(new NpgsqlParameter<string>("model", model));
        }

        if (filter.Fingerprint is { } fingerprint)
        {
            sql.AppendLine("      AND f.error_fingerprint = @fingerprint");
            command.Parameters.Add(new NpgsqlParameter<Guid>("fingerprint", fingerprint));
        }

        sql.AppendLine(")");
    }

    private static string? Text(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
