using Npgsql;
using Pulse.Core.Metrics;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>
/// Model-call totals with latency percentiles from merged histograms, what the
/// prompt cache read, wrote and saved (docs/decisions/0042), and how long the
/// calls that streamed took to their first token (docs/decisions/0054).
/// </summary>
public sealed record CallStats(
    long Calls,
    long Errors,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    double? AvgMs,
    double? P50Ms,
    double? P95Ms,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0,
    decimal CacheSavedUsd = 0,
    long StreamedCalls = 0,
    double? FirstTokenP50Ms = null,
    double? FirstTokenP95Ms = null);

/// <summary>One point of a series: the bucket that starts at <paramref name="At"/>.</summary>
public sealed record MetricsPoint(DateTimeOffset At, CallStats Stats);

/// <summary>One provider and model: totals over the window and, for the costliest models, a series.</summary>
public sealed record ModelMetrics(string Provider, string Model, CallStats Totals, IReadOnlyList<MetricsPoint> Series);

/// <summary>Everything the Models page draws for one window.</summary>
public sealed record ModelMetricsReport(
    TimeWindow Window,
    MetricsInterval Interval,
    CallStats Totals,
    IReadOnlyList<MetricsPoint> Series,
    IReadOnlyList<ModelMetrics> Models);

/// <summary>
/// Reads model-call metrics from per-minute rollups, never from raw spans.
/// Histograms are summed in the database (<c>pulse_sum_histograms</c>) and turned
/// into percentiles here, so p50 and p95 of any bucket size are within one
/// histogram bucket of the truth (docs/decisions/0017).
/// </summary>
public sealed class ModelMetricsReader(NpgsqlDataSource dataSource)
{
    /// <summary>Models listed with totals, the most expensive first.</summary>
    public const int MaxModels = 100;

    /// <summary>Models that also get a time series.</summary>
    public const int MaxModelSeries = 8;

    private const int CommandTimeoutSeconds = 15;

    private const string Measures =
        "sum(calls)::bigint, sum(errors)::bigint, sum(input_tokens)::bigint, sum(output_tokens)::bigint, " +
        "sum(cost_usd), sum(duration_ms_sum), pulse_sum_histograms(latency_histogram), " +
        "sum(cache_read_tokens)::bigint, sum(cache_write_tokens)::bigint, sum(cache_saved_usd), " +
        "pulse_sum_histograms(first_token_histogram)";

    /// <summary>Buckets are aligned to whole UTC days counted from this instant.</summary>
    private static readonly DateTime Origin = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<ModelMetricsReport> ReadAsync(
        Guid projectId, TimeWindow window, MetricsInterval interval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interval);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        var models = new List<(string Provider, string Model, Measured Totals)>();
        await using (var command = Command(
            connection,
            $"""
            SELECT provider, model, {Measures}
            FROM rollups_minute
            WHERE project_id = @project AND bucket >= @from AND bucket < @to
            GROUP BY provider, model
            ORDER BY sum(cost_usd) DESC, sum(calls) DESC, provider, model
            LIMIT {MaxModels}
            """,
            projectId,
            window,
            interval))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                models.Add((reader.GetString(0), reader.GetString(1), Measured.Read(reader, 2)));
            }
        }

        var series = new List<(DateTimeOffset At, Measured Value)>();
        await using (var command = Command(
            connection,
            $"""
            SELECT date_bin(@step, bucket, @origin), {Measures}
            FROM rollups_minute
            WHERE project_id = @project AND bucket >= @from AND bucket < @to
            GROUP BY 1
            ORDER BY 1
            """,
            projectId,
            window,
            interval))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                series.Add((Utc(reader.GetFieldValue<DateTime>(0)), Measured.Read(reader, 1)));
            }
        }

        var charted = models.Take(MaxModelSeries).ToList();
        var perModel = charted.ToDictionary(m => (m.Provider, m.Model), _ => new List<MetricsPoint>());
        if (charted.Count > 0)
        {
            await using var command = Command(
                connection,
                $"""
                SELECT date_bin(@step, r.bucket, @origin), r.provider, r.model, {Measures}
                FROM rollups_minute r
                JOIN unnest(@providers, @models) AS m(provider, model)
                  ON r.provider = m.provider AND r.model = m.model
                WHERE r.project_id = @project AND r.bucket >= @from AND r.bucket < @to
                GROUP BY 1, 2, 3
                ORDER BY 2, 3, 1
                """,
                projectId,
                window,
                interval);
            command.Parameters.Add(new NpgsqlParameter<string[]>("providers", [.. charted.Select(m => m.Provider)]));
            command.Parameters.Add(new NpgsqlParameter<string[]>("models", [.. charted.Select(m => m.Model)]));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                perModel[(reader.GetString(1), reader.GetString(2))]
                    .Add(new MetricsPoint(Utc(reader.GetFieldValue<DateTime>(0)), Measured.Read(reader, 3).ToStats()));
            }
        }

        return new ModelMetricsReport(
            window,
            interval,
            series.Aggregate(Measured.Zero, (total, point) => total + point.Value).ToStats(),
            [.. series.Select(p => new MetricsPoint(p.At, p.Value.ToStats()))],
            [.. models.Select(m => new ModelMetrics(
                m.Provider,
                m.Model,
                m.Totals.ToStats(),
                perModel.TryGetValue((m.Provider, m.Model), out var points) ? points : []))]);
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, string sql, Guid projectId, TimeWindow window, MetricsInterval interval)
    {
        var command = new NpgsqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("from", window.From.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("to", window.To.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("step", interval.Step));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("origin", Origin));
        return command;
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    /// <summary>Summed rollup measures; still additive, unlike percentiles.</summary>
    private sealed record Measured(
        long Calls,
        long Errors,
        long InputTokens,
        long OutputTokens,
        decimal CostUsd,
        double DurationMsSum,
        IReadOnlyList<int> Histogram,
        long CacheReadTokens,
        long CacheWriteTokens,
        decimal CacheSavedUsd,
        IReadOnlyList<int> FirstToken)
    {
        public static Measured Zero { get; } = new(0, 0, 0, 0, 0, 0, [], 0, 0, 0, []);

        public static Measured Read(NpgsqlDataReader reader, int first) => new(
            reader.GetInt64(first),
            reader.GetInt64(first + 1),
            reader.GetInt64(first + 2),
            reader.GetInt64(first + 3),
            reader.GetDecimal(first + 4),
            reader.GetDouble(first + 5),
            reader.GetFieldValue<int[]>(first + 6),
            reader.GetInt64(first + 7),
            reader.GetInt64(first + 8),
            reader.GetDecimal(first + 9),
            reader.GetFieldValue<int[]>(first + 10));

        public static Measured operator +(Measured left, Measured right) => new(
            left.Calls + right.Calls,
            left.Errors + right.Errors,
            left.InputTokens + right.InputTokens,
            left.OutputTokens + right.OutputTokens,
            left.CostUsd + right.CostUsd,
            left.DurationMsSum + right.DurationMsSum,
            LatencyHistogram.Merge(left.Histogram, right.Histogram),
            left.CacheReadTokens + right.CacheReadTokens,
            left.CacheWriteTokens + right.CacheWriteTokens,
            left.CacheSavedUsd + right.CacheSavedUsd,
            LatencyHistogram.Merge(left.FirstToken, right.FirstToken));

        public CallStats ToStats() => new(
            Calls,
            Errors,
            InputTokens,
            OutputTokens,
            CostUsd,
            Calls == 0 ? null : DurationMsSum / Calls,
            LatencyHistogram.Percentile(Histogram, 0.50),
            LatencyHistogram.Percentile(Histogram, 0.95),
            CacheReadTokens,
            CacheWriteTokens,
            CacheSavedUsd,
            FirstToken.Sum(count => (long)count),
            LatencyHistogram.Percentile(FirstToken, 0.50),
            LatencyHistogram.Percentile(FirstToken, 0.95));
    }
}
