using Npgsql;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>Ratings of the traces that started in one bucket.</summary>
public sealed record FeedbackPoint(DateTimeOffset At, long Up, long Down);

/// <summary>What people thought of the traces that started in a window.</summary>
/// <param name="Window">The window.</param>
/// <param name="Interval">The step of the series.</param>
/// <param name="Up">Traces rated up.</param>
/// <param name="Down">Traces rated down.</param>
/// <param name="Comments">Rated traces with a comment.</param>
/// <param name="Series">The ratings bucket by bucket; only buckets with ratings are listed.</param>
public sealed record FeedbackReport(
    TimeWindow Window, MetricsInterval Interval, long Up, long Down, long Comments, IReadOnlyList<FeedbackPoint> Series);

/// <summary>
/// Counts ratings by when the rated trace started, not by when someone clicked, so a
/// change to the app shows where it happened (docs/decisions/0051).
/// </summary>
public sealed class FeedbackMetricsReader(NpgsqlDataSource dataSource)
{
    private const int CommandTimeoutSeconds = 15;

    /// <summary>Buckets are aligned to whole UTC days counted from this instant.</summary>
    private static readonly DateTime Origin = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<FeedbackReport> ReadAsync(
        Guid projectId, TimeWindow window, MetricsInterval interval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interval);
        var days = window.StorageDays;
        await using var command = dataSource.CreateCommand(
            """
            SELECT date_bin(@step, t.started_at, @origin),
                   count(*) FILTER (WHERE f.rating = 1), count(*) FILTER (WHERE f.rating = 0), count(f.comment)
            FROM trace_feedback f
            JOIN traces t ON t.project_id = f.project_id AND t.trace_id = f.trace_id
                AND t.day = f.day AND t.retention_days = f.retention_days
            WHERE f.project_id = @project
              AND f.day BETWEEN @first_day AND @last_day
              AND t.day BETWEEN @first_day AND @last_day
              AND t.started_at >= @from AND t.started_at < @to
            GROUP BY 1
            ORDER BY 1
            """);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("first_day", days.First));
        command.Parameters.Add(new NpgsqlParameter<DateOnly>("last_day", days.Last));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("from", window.From.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("to", window.To.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("step", interval.Step));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("origin", Origin));

        var series = new List<FeedbackPoint>();
        long comments = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            series.Add(new FeedbackPoint(
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(0), DateTimeKind.Utc)),
                reader.GetInt64(1),
                reader.GetInt64(2)));
            comments += reader.GetInt64(3);
        }

        return new FeedbackReport(window, interval, series.Sum(p => p.Up), series.Sum(p => p.Down), comments, series);
    }
}
