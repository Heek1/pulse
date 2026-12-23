using System.Text;
using Npgsql;
using Pulse.Core.Ingest;

namespace Pulse.Data.Query;

/// <summary>
/// The SQL that sessions and users share: both are traces grouped when they are
/// read (docs/decisions/0049 and 0052).
/// </summary>
internal static class TraceGroups
{
    /// <summary>
    /// What a group of rows in <c>traces t</c>, joined to their feedback <c>f</c>, adds up
    /// to. A trace stored on two days counts once. Needs <see cref="AddParameters"/>.
    /// </summary>
    public const string Totals =
        """
        count(DISTINCT t.trace_id) AS traces,
        count(DISTINCT t.trace_id) FILTER (WHERE t.status = @error_status) AS error_traces,
        sum(t.input_tokens)::bigint AS input_tokens,
        sum(t.output_tokens)::bigint AS output_tokens,
        sum(t.total_cost_usd) AS cost_usd,
        count(DISTINCT t.trace_id) FILTER (WHERE f.rating = 1) AS rated_up,
        count(DISTINCT t.trace_id) FILTER (WHERE f.rating = 0) AS rated_down
        """;

    public static void AddParameters(NpgsqlCommand command) =>
        command.Parameters.Add(new NpgsqlParameter<short>("error_status", (short)SpanStatus.Error));

    /// <summary>Keeps the groups with a failed trace, or those without one.</summary>
    public static void AppendHaving(StringBuilder sql, SpanStatus? status)
    {
        switch (status)
        {
            case SpanStatus.Error:
                sql.AppendLine("    HAVING bool_or(t.status = @error_status)");
                break;
            case SpanStatus.Ok:
                sql.AppendLine("    HAVING NOT bool_or(t.status = @error_status)");
                break;
        }
    }
}
