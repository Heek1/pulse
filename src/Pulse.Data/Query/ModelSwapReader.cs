using Npgsql;
using Pulse.Core.Query;
using Pulse.Core.Simulation;

namespace Pulse.Data.Query;

/// <summary>
/// Reads the token counts and recorded costs of a window's model calls per UTC
/// day, per feature (the trace name) and per user, in one pass over the spans,
/// plus every model's latency histogram from the rollups (docs/decisions/0022).
/// </summary>
public sealed class ModelSwapReader(NpgsqlDataSource dataSource)
{
    /// <summary>The longest window a simulation reads: a month of raw spans.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);

    private const int CommandTimeoutSeconds = 30;

    private const string UsageSql =
        """
        SELECT
          CASE WHEN GROUPING(u.day) = 0 THEN 0 WHEN GROUPING(u.feature) = 0 THEN 1 ELSE 2 END,
          to_char(u.day, 'YYYY-MM-DD'), u.feature, u.user_ref, u.provider, u.model,
          count(*) FILTER (WHERE u.cost_usd IS NOT NULL),
          coalesce(sum(u.input_tokens) FILTER (WHERE u.cost_usd IS NOT NULL), 0)::bigint,
          coalesce(sum(u.output_tokens) FILTER (WHERE u.cost_usd IS NOT NULL), 0)::bigint,
          coalesce(sum(u.cost_usd), 0),
          count(*) FILTER (WHERE u.cost_usd IS NULL),
          coalesce(sum(u.cache_read_tokens) FILTER (WHERE u.cost_usd IS NOT NULL), 0)::bigint,
          coalesce(sum(u.cache_write_tokens) FILTER (WHERE u.cost_usd IS NOT NULL), 0)::bigint
        FROM (
          SELECT (s.started_at AT TIME ZONE 'UTC')::date AS day, t.name AS feature, t.user_ref,
                 s.provider, s.model, s.input_tokens, s.output_tokens, s.cost_usd,
                 s.cache_read_tokens, s.cache_write_tokens
          FROM spans s
          LEFT JOIN traces t
            ON t.project_id = s.project_id AND t.trace_id = s.trace_id
           AND t.day = s.day AND t.retention_days = s.retention_days
          WHERE s.project_id = @project
            AND s.day BETWEEN @first_day AND @last_day
            AND s.started_at >= @from AND s.started_at < @to
            AND s.kind = 0 AND s.provider IS NOT NULL AND s.model IS NOT NULL
            AND (s.input_tokens IS NOT NULL OR s.output_tokens IS NOT NULL)
            AND (@source_provider::text IS NULL OR (s.provider = @source_provider AND s.model = @source_model))
        ) u
        GROUP BY GROUPING SETS ((u.day, u.provider, u.model), (u.feature, u.provider, u.model), (u.user_ref, u.provider, u.model))
        """;

    private const string LatencySql =
        """
        SELECT provider, model, sum(calls)::bigint, pulse_sum_histograms(latency_histogram)
        FROM rollups_minute
        WHERE project_id = @project AND bucket >= @from AND bucket < @to
        GROUP BY provider, model
        """;

    /// <summary>
    /// The calls of <paramref name="window"/> (at most <see cref="MaxWindow"/>), all of
    /// them or only those of one source model when <paramref name="source"/> is given.
    /// </summary>
    public async Task<SwapUsageReport> ReadAsync(
        Guid projectId, TimeWindow window, (string Provider, string Model)? source, CancellationToken cancellationToken)
    {
        if (window.Length > MaxWindow)
        {
            throw new ArgumentException($"A simulation reads at most {MaxWindow.TotalDays} days.", nameof(window));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        List<SwapUsage> days = [], features = [], users = [];
        await using (var command = new NpgsqlCommand(UsageSql, connection) { CommandTimeout = CommandTimeoutSeconds })
        {
            var storage = window.StorageDays;
            command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", storage.First));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", storage.Last));
            command.Parameters.Add(new NpgsqlParameter<DateTime>("from", window.From.UtcDateTime));
            command.Parameters.Add(new NpgsqlParameter<DateTime>("to", window.To.UtcDateTime));
            command.Parameters.Add(new NpgsqlParameter("source_provider", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)source?.Provider ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("source_model", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)source?.Model ?? DBNull.Value });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var set = reader.GetInt32(0);
                var key = reader.IsDBNull(1 + set) ? null : reader.GetString(1 + set);
                var usage = new SwapUsage(
                    key,
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    reader.GetDecimal(9),
                    reader.GetInt64(10),
                    reader.GetInt64(11),
                    reader.GetInt64(12));
                (set switch { 0 => days, 1 => features, _ => users }).Add(usage);
            }
        }

        var latency = new List<ObservedLatency>();
        await using (var command = new NpgsqlCommand(LatencySql, connection) { CommandTimeout = CommandTimeoutSeconds })
        {
            command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
            command.Parameters.Add(new NpgsqlParameter<DateTime>("from", window.From.UtcDateTime));
            command.Parameters.Add(new NpgsqlParameter<DateTime>("to", window.To.UtcDateTime));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                latency.Add(new ObservedLatency(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetFieldValue<int[]>(3)));
            }
        }

        return new SwapUsageReport(days, features, users, latency);
    }
}
