using Npgsql;
using Pulse.Core.Metrics;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>
/// Model calls made with one version of a prompt over a window. Latency percentiles
/// come from merged histograms; cost covers the priced calls only.
/// </summary>
/// <param name="Version">The version; <see langword="null"/> for calls made without one.</param>
/// <param name="Calls">Model calls made with it.</param>
/// <param name="PricedCalls">Of those, the calls Pulse could price.</param>
/// <param name="Errors">Calls that failed.</param>
/// <param name="InputTokens">Input tokens of the calls.</param>
/// <param name="OutputTokens">Output tokens of the calls.</param>
/// <param name="CostUsd">Cost of the priced calls.</param>
/// <param name="AvgMs">Mean duration; <see langword="null"/> without calls.</param>
/// <param name="P50Ms">Median duration, from the latency histogram.</param>
/// <param name="P95Ms">95th percentile duration, from the latency histogram.</param>
/// <param name="Models">The models it ran on, by name.</param>
/// <param name="FirstSeen">The UTC hour of its first call in the window.</param>
/// <param name="LastSeen">The UTC hour of its last call in the window.</param>
public sealed record PromptVersionStats(
    string? Version,
    long Calls,
    long PricedCalls,
    long Errors,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    double? AvgMs,
    double? P50Ms,
    double? P95Ms,
    IReadOnlyList<string> Models,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

/// <summary>One prompt over a window: totals over all its versions, and its most recent versions.</summary>
/// <param name="Name">The prompt's name.</param>
/// <param name="Calls">Model calls made with any version of it.</param>
/// <param name="Errors">Of those, the calls that failed.</param>
/// <param name="CostUsd">Cost of its priced calls.</param>
/// <param name="VersionCount">Versions seen in the window, the version-less calls counting as one.</param>
/// <param name="Versions">Its most recently used versions, the latest first.</param>
public sealed record PromptSummary(
    string Name, long Calls, long Errors, decimal CostUsd, int VersionCount, IReadOnlyList<PromptVersionStats> Versions);

/// <summary>The prompts used in a window, the most used first.</summary>
public sealed record PromptList(TimeWindow Window, IReadOnlyList<PromptSummary> Prompts);

/// <summary>One bucket of a version's series.</summary>
public sealed record PromptPoint(DateTimeOffset At, PromptVersionStats Stats);

/// <summary>A version's series, bucket by bucket; only buckets with calls are listed.</summary>
public sealed record PromptVersionSeries(string? Version, IReadOnlyList<PromptPoint> Points);

/// <summary>One evaluator's verdicts on the calls made with one version of a prompt.</summary>
/// <param name="EvaluatorId">The evaluator.</param>
/// <param name="EvaluatorName">Its current name.</param>
/// <param name="Kind">Whether it is a <c>rule</c> or a <c>judge</c>.</param>
/// <param name="Version">The version; <see langword="null"/> for calls made without one.</param>
/// <param name="Passed">Calls that passed.</param>
/// <param name="Checked">Calls it checked.</param>
public sealed record PromptEvalTally(Guid EvaluatorId, string EvaluatorName, string Kind, string? Version, long Passed, long Checked);

/// <summary>
/// What people thought of the traces that used one version of a prompt (docs/decisions/0051).
/// A trace that used two versions counts for both.
/// </summary>
/// <param name="Version">The version; <see langword="null"/> for calls made without one.</param>
/// <param name="Up">Traces rated up.</param>
/// <param name="Down">Traces rated down.</param>
public sealed record PromptRatings(string? Version, long Up, long Down);

/// <summary>Everything the Prompts page shows for one prompt: its versions side by side.</summary>
public sealed record PromptReport(
    TimeWindow Window,
    MetricsInterval Interval,
    PromptSummary Prompt,
    IReadOnlyList<PromptVersionSeries> Series,
    IReadOnlyList<PromptEvalTally> Evals,
    IReadOnlyList<PromptRatings> Ratings);

/// <summary>
/// Reads prompt versions from the hourly prompt rollups, pass rates from
/// <c>eval_results</c> (docs/decisions/0048) and ratings from <c>trace_feedback</c>. A version that changed on every call
/// would add a row per call, so the lists are capped: <see cref="MaxPrompts"/>
/// prompts, each with its <see cref="MaxVersions"/> most recently used versions.
/// </summary>
public sealed class PromptMetricsReader(NpgsqlDataSource dataSource)
{
    /// <summary>Prompts listed, the most used first.</summary>
    public const int MaxPrompts = 50;

    /// <summary>Versions listed per prompt, the most recently used first.</summary>
    public const int MaxVersions = 20;

    private const int CommandTimeoutSeconds = 15;

    /// <summary>A version's measures, in the order <see cref="ReadStats"/> reads them after the version.</summary>
    private const string Measures =
        """
        sum(calls)::bigint AS calls, sum(priced_calls)::bigint AS priced, sum(errors)::bigint AS errors,
        sum(input_tokens)::bigint AS input, sum(output_tokens)::bigint AS output, sum(cost_usd) AS cost,
        sum(duration_ms_sum) AS duration, pulse_sum_histograms(latency_histogram) AS histogram,
        coalesce(array_agg(DISTINCT model ORDER BY model) FILTER (WHERE model <> ''), '{}') AS models,
        min(bucket) AS first_seen, max(bucket) AS last_seen
        """;

    /// <summary>Counts are kept per hour, so no series step is finer.</summary>
    public static readonly TimeSpan Resolution = TimeSpan.FromHours(1);

    /// <summary>Buckets are aligned to whole UTC days counted from this instant.</summary>
    private static readonly DateTime Origin = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The prompts used in the window, each with its most recent versions.</summary>
    public async Task<PromptList> ListAsync(Guid projectId, TimeWindow window, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, Summaries(byName: false), projectId, window);
        return new PromptList(window, await ReadSummariesAsync(command, cancellationToken));
    }

    /// <summary>
    /// One prompt's most recent versions with a series, each evaluator's pass rate and
    /// people's ratings per version, or <see langword="null"/> if the prompt made no calls in the window.
    /// </summary>
    public async Task<PromptReport?> ReadAsync(
        Guid projectId, string name, TimeWindow window, MetricsInterval interval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interval);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        PromptSummary? prompt;
        await using (var command = Command(connection, Summaries(byName: true), projectId, window))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("name", name));
            prompt = (await ReadSummariesAsync(command, cancellationToken)).SingleOrDefault();
        }

        if (prompt is null)
        {
            return null;
        }

        string[] versions = [.. prompt.Versions.Select(v => v.Version ?? string.Empty)];
        var series = versions.ToDictionary(v => v, _ => new List<PromptPoint>(), StringComparer.Ordinal);
        await using (var command = Command(
            connection,
            $"""
            SELECT date_bin(@step, bucket, @origin), prompt_version, {Measures}
            FROM prompt_rollups_hour
            WHERE project_id = @project AND bucket >= @from AND bucket < @to
              AND prompt_name = @name AND prompt_version = ANY(@versions)
            GROUP BY 1, 2
            ORDER BY 2, 1
            """,
            projectId,
            window))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("name", name));
            command.Parameters.Add(new NpgsqlParameter<string[]>("versions", versions));
            command.Parameters.Add(new NpgsqlParameter<TimeSpan>("step", interval.Step));
            command.Parameters.Add(new NpgsqlParameter<DateTime>("origin", Origin));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                series[reader.GetString(1)].Add(new PromptPoint(Utc(reader.GetFieldValue<DateTime>(0)), ReadStats(reader, 1)));
            }
        }

        var evals = new List<PromptEvalTally>();
        var days = StorageDays.Around(window.From, window.To);
        await using (var command = Command(
            connection,
            """
            SELECT r.evaluator_id, e.name, e.kind, coalesce(r.prompt_version, ''), count(*) FILTER (WHERE r.passed), count(*)
            FROM eval_results r
            JOIN evaluators e ON e.id = r.evaluator_id AND e.project_id = r.project_id
            WHERE r.project_id = @project
              AND r.day BETWEEN @first_day AND @last_day
              AND r.started_at >= @from AND r.started_at < @to
              AND r.prompt_name = @name AND coalesce(r.prompt_version, '') = ANY(@versions)
            GROUP BY 1, 2, 3, 4
            ORDER BY 2, 1, 4
            """,
            projectId,
            window))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("name", name));
            command.Parameters.Add(new NpgsqlParameter<string[]>("versions", versions));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                evals.Add(new PromptEvalTally(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    Version(reader.GetString(3)),
                    reader.GetInt64(4),
                    reader.GetInt64(5)));
            }
        }

        // The calls count at their own time, as in the rollups. Feedback knows its trace's partition, so each lookup touches one.
        var ratings = new List<PromptRatings>();
        await using (var command = Command(
            connection,
            """
            SELECT coalesce(s.prompt_version, ''),
                   count(DISTINCT f.trace_id) FILTER (WHERE f.rating = 1),
                   count(DISTINCT f.trace_id) FILTER (WHERE f.rating = 0)
            FROM trace_feedback f
            JOIN spans s ON s.project_id = f.project_id AND s.trace_id = f.trace_id
                AND s.day = f.day AND s.retention_days = f.retention_days
            WHERE f.project_id = @project
              AND f.day BETWEEN @first_day AND @last_day
              AND s.day BETWEEN @first_day AND @last_day
              AND s.started_at >= @from AND s.started_at < @to
              AND s.prompt_name = @name AND coalesce(s.prompt_version, '') = ANY(@versions)
            GROUP BY 1
            """,
            projectId,
            window))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("name", name));
            command.Parameters.Add(new NpgsqlParameter<string[]>("versions", versions));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ratings.Add(new PromptRatings(Version(reader.GetString(0)), reader.GetInt64(1), reader.GetInt64(2)));
            }
        }

        return new PromptReport(
            window,
            interval,
            prompt,
            [.. versions.Select(v => new PromptVersionSeries(Version(v), series[v]))],
            evals,
            [.. ratings.OrderBy(r => Array.IndexOf(versions, r.Version ?? string.Empty))]);
    }

    /// <summary>
    /// Versions of the most used prompts (or of the prompt named <c>@name</c>), each
    /// prompt's most recently used first, with the prompt's totals over every version.
    /// </summary>
    private static string Summaries(bool byName) =>
        $"""
        WITH versions AS (
            SELECT prompt_name, prompt_version, {Measures}
            FROM prompt_rollups_hour
            WHERE project_id = @project AND bucket >= @from AND bucket < @to{(byName ? " AND prompt_name = @name" : string.Empty)}
            GROUP BY prompt_name, prompt_version
        ),
        prompts AS (
            SELECT prompt_name, sum(calls)::bigint AS calls, sum(errors)::bigint AS errors, sum(cost) AS cost,
                   count(*)::int AS version_count
            FROM versions
            GROUP BY prompt_name
            ORDER BY 2 DESC, prompt_name
            LIMIT {MaxPrompts}
        ),
        ranked AS (
            SELECT v.*, row_number() OVER (
                       PARTITION BY v.prompt_name ORDER BY v.last_seen DESC, v.first_seen DESC, v.prompt_version DESC) AS rank
            FROM versions v
        )
        SELECT p.prompt_name, p.calls, p.errors, p.cost, p.version_count,
               r.prompt_version, r.calls, r.priced, r.errors, r.input, r.output, r.cost, r.duration, r.histogram,
               r.models, r.first_seen, r.last_seen
        FROM prompts p
        JOIN ranked r ON r.prompt_name = p.prompt_name AND r.rank <= {MaxVersions}
        ORDER BY p.calls DESC, p.prompt_name, r.rank
        """;

    private static async Task<List<PromptSummary>> ReadSummariesAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var prompts = new List<PromptSummary>();
        List<PromptVersionStats> versions = [];
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (prompts.Count == 0 || !string.Equals(prompts[^1].Name, name, StringComparison.Ordinal))
            {
                versions = [];
                prompts.Add(new PromptSummary(name, reader.GetInt64(1), reader.GetInt64(2), reader.GetDecimal(3), reader.GetInt32(4), versions));
            }

            versions.Add(ReadStats(reader, 5));
        }

        return prompts;
    }

    /// <summary>A version (at <paramref name="first"/>) and the <see cref="Measures"/> after it.</summary>
    private static PromptVersionStats ReadStats(NpgsqlDataReader reader, int first)
    {
        var calls = reader.GetInt64(first + 1);
        var histogram = reader.GetFieldValue<int[]>(first + 8);
        return new PromptVersionStats(
            Version(reader.GetString(first)),
            calls,
            reader.GetInt64(first + 2),
            reader.GetInt64(first + 3),
            reader.GetInt64(first + 4),
            reader.GetInt64(first + 5),
            reader.GetDecimal(first + 6),
            calls == 0 ? null : reader.GetDouble(first + 7) / calls,
            LatencyHistogram.Percentile(histogram, 0.50),
            LatencyHistogram.Percentile(histogram, 0.95),
            reader.GetFieldValue<string[]>(first + 9),
            Utc(reader.GetFieldValue<DateTime>(first + 10)),
            Utc(reader.GetFieldValue<DateTime>(first + 11)));
    }

    /// <summary>The rollup keys "no version" as an empty string.</summary>
    private static string? Version(string stored) => stored.Length == 0 ? null : stored;

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, Guid projectId, TimeWindow window)
    {
        var command = new NpgsqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("from", window.From.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("to", window.To.UtcDateTime));
        return command;
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
