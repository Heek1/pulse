using System.Text;
using Npgsql;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>
/// A user: the totals of their traces that started in the window asked for, from
/// the first one's start to the last one's end. <c>Sessions</c> counts the
/// sessions those traces name.
/// </summary>
public sealed record UserSummary(
    string UserRef,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    long Sessions,
    long Traces,
    long ErrorTraces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long RatedUp,
    long RatedDown);

/// <summary>One page of users in the order asked for.</summary>
public sealed record UserPage(IReadOnlyList<UserSummary> Items, ActivityCursor? Next);

/// <summary>
/// Totals over every user a filter matches. <c>TopUsers</c> is a tenth of them, rounded
/// up, and <c>TopCostUsd</c> what the costliest that many cost. <c>UnnamedTraces</c> counts
/// the window's traces that name no user, whatever the filter.
/// </summary>
public sealed record UserTotals(
    long Users,
    long ErrorUsers,
    long Traces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long TopUsers,
    decimal TopCostUsd,
    long UnnamedTraces);

/// <summary>
/// Reads users: the traces of a project that share a <c>user_ref</c>, grouped when
/// read (docs/decisions/0052). As in <see cref="TraceReader"/>, every query is
/// scoped to one project and bounded by storage days.
/// </summary>
public sealed class UserReader(NpgsqlDataSource dataSource)
{
    public const int MaxPageSize = 100;

    private const int CommandTimeoutSeconds = 15;

    public async Task<UserPage> ListAsync(
        Guid projectId, UserFilter filter, UserOrder order, ActivityCursor? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxPageSize);
        if (after is not null && order != UserOrder.Recent)
        {
            throw new ArgumentException("Only the most recent first order has further pages.", nameof(after));
        }

        // One fixed fragment per order; nothing from the request is spliced in. Refs
        // are compared byte by byte, so pages do not depend on the database's locale.
        var orderBy = order switch
        {
            UserOrder.Costliest => "cost_usd DESC, last_seen_at DESC, user_ref COLLATE \"C\" DESC",
            UserOrder.Busiest => "traces DESC, last_seen_at DESC, user_ref COLLATE \"C\" DESC",
            UserOrder.Failing => "error_traces DESC, last_seen_at DESC, user_ref COLLATE \"C\" DESC",
            UserOrder.Recent => "last_seen_at DESC, user_ref COLLATE \"C\" DESC",
            _ => throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown order."),
        };

        await using var command = dataSource.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var sql = new StringBuilder();
        AppendUsers(sql, command, projectId, filter);
        sql.AppendLine("SELECT * FROM users");
        if (after is { } cursor)
        {
            sql.AppendLine("WHERE (last_seen_at, user_ref COLLATE \"C\") < (@after_seen, @after_ref)");
            command.Parameters.Add(new NpgsqlParameter<DateTime>("after_seen", cursor.At.UtcDateTime));
            command.Parameters.Add(new NpgsqlParameter<string>("after_ref", cursor.Ref));
        }

        // A list by latest activity reads one extra row to say whether there is a next page.
        var paged = order == UserOrder.Recent;
        sql.Append("ORDER BY ").AppendLine(orderBy).Append("LIMIT @limit");
        command.Parameters.Add(new NpgsqlParameter<int>("limit", paged ? limit + 1 : limit));
        command.CommandText = sql.ToString();

        var items = new List<UserSummary>(limit + 1);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(ReadUser(reader));
            }
        }

        if (!paged || items.Count <= limit)
        {
            return new UserPage(items, null);
        }

        items.RemoveAt(limit);
        var last = items[^1];
        return new UserPage(items, new ActivityCursor(last.LastSeenAt, last.UserRef));
    }

    /// <summary>Totals over every user the filter matches.</summary>
    public async Task<UserTotals> SummarizeAsync(Guid projectId, UserFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var command = dataSource.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var sql = new StringBuilder();
        AppendUsers(sql, command, projectId, filter);

        // The window's parameters are the ones AppendUsers added.
        sql.Append(
            """
            , ranked AS (
                SELECT u.*, row_number() OVER (ORDER BY u.cost_usd DESC) AS place, (count(*) OVER () + 9) / 10 AS top_users
                FROM users u
            )
            SELECT count(*), count(*) FILTER (WHERE error_traces > 0), coalesce(sum(traces), 0)::bigint,
                   coalesce(sum(input_tokens), 0)::bigint, coalesce(sum(output_tokens), 0)::bigint, coalesce(sum(cost_usd), 0),
                   coalesce(max(top_users), 0), coalesce(sum(cost_usd) FILTER (WHERE place <= top_users), 0),
                   (SELECT count(DISTINCT t.trace_id)
                    FROM traces t
                    WHERE t.project_id = @project
                      AND t.day BETWEEN @first_day AND @last_day
                      AND t.started_at >= @from AND t.started_at < @to
                      AND t.user_ref IS NULL)
            FROM ranked
            """);
        command.CommandText = sql.ToString();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new UserTotals(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetDecimal(5),
            reader.GetInt64(6),
            reader.GetDecimal(7),
            reader.GetInt64(8));
    }

    /// <summary>
    /// Appends <c>WITH users AS (…)</c>: the window's traces that name a user,
    /// grouped by them. Only fixed SQL is appended and every value is a parameter.
    /// </summary>
    private static void AppendUsers(StringBuilder sql, NpgsqlCommand command, Guid projectId, UserFilter filter)
    {
        sql.AppendLine(
            $"""
            WITH users AS (
                SELECT t.user_ref,
                min(t.started_at) AS first_seen_at,
                max(coalesce(t.ended_at, t.started_at)) AS last_seen_at,
                count(DISTINCT t.session_ref) AS sessions,
                {TraceGroups.Totals}
                FROM traces t {TraceReader.FeedbackJoin}
            """);
        TraceReader.AppendWhere(sql, command, projectId, new TraceFilter { Window = filter.Window, UserRef = filter.UserRef });
        sql.AppendLine("      AND t.user_ref IS NOT NULL").AppendLine("    GROUP BY t.user_ref");
        TraceGroups.AddParameters(command);
        TraceGroups.AppendHaving(sql, filter.Status);
        sql.AppendLine(")");
    }

    private static UserSummary ReadUser(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetFieldValue<DateTimeOffset>(1),
        reader.GetFieldValue<DateTimeOffset>(2),
        reader.GetInt64(3),
        reader.GetInt64(4),
        reader.GetInt64(5),
        reader.GetInt64(6),
        reader.GetInt64(7),
        reader.GetDecimal(8),
        reader.GetInt64(9),
        reader.GetInt64(10));
}
