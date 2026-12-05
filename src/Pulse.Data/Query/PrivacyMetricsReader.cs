using Npgsql;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>One kind of masked value over the window.</summary>
/// <param name="Kind">The SDK's name for it: <c>email</c>, <c>card</c>, a custom pattern's name, or <c>redact_failed</c>.</param>
/// <param name="Masked">Values of this kind the SDK replaced.</param>
/// <param name="Spans">Spans in which it replaced at least one.</param>
public sealed record PrivacyKindTotal(string Kind, long Masked, long Spans);

/// <summary>One bucket of the series: everything masked in it, and the charted kinds one by one.</summary>
public sealed record PrivacyPoint(DateTimeOffset At, long Masked, IReadOnlyDictionary<string, long> Kinds);

/// <summary>A span name in which values were masked, with its kinds.</summary>
public sealed record PrivacySpanName(string Name, long Masked, IReadOnlyDictionary<string, long> Kinds);

/// <summary>Everything the Privacy Shield page draws for one window: counts only, never a value.</summary>
public sealed record PrivacyReport(
    TimeWindow Window,
    MetricsInterval Interval,
    long Masked,
    IReadOnlyList<PrivacyKindTotal> Kinds,
    IReadOnlyList<PrivacyPoint> Series,
    IReadOnlyList<PrivacySpanName> SpanNames);

/// <summary>
/// Reads what the SDK's Privacy Shield masked from hourly rollups (docs/decisions/0025).
/// The rollups hold counts by kind and span name, so this reader cannot return a
/// masked value, a placeholder or the trace it came from.
/// </summary>
public sealed class PrivacyMetricsReader(NpgsqlDataSource dataSource)
{
    /// <summary>Kinds listed with totals, the most masked first.</summary>
    public const int MaxKinds = 64;

    /// <summary>Kinds broken out in the series; the rest count only towards each point's total.</summary>
    public const int MaxSeriesKinds = 8;

    /// <summary>Span names listed, the most masked first.</summary>
    public const int MaxSpanNames = 10;

    private const int CommandTimeoutSeconds = 15;

    private const string InWindow = "project_id = @project AND bucket >= @from AND bucket < @to";

    /// <summary>Counts are kept per hour, so no series step is finer.</summary>
    public static readonly TimeSpan Resolution = TimeSpan.FromHours(1);

    /// <summary>Buckets are aligned to whole UTC days counted from this instant.</summary>
    private static readonly DateTime Origin = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<PrivacyReport> ReadAsync(
        Guid projectId, TimeWindow window, MetricsInterval interval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interval);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        var kinds = new List<PrivacyKindTotal>();
        var masked = 0L;
        await using (var command = Command(
            connection,
            $"""
            SELECT kind, sum(masked)::bigint, sum(spans)::bigint, (sum(sum(masked)) OVER ())::bigint
            FROM privacy_rollups_hour
            WHERE {InWindow}
            GROUP BY kind
            ORDER BY 2 DESC, kind
            LIMIT {MaxKinds}
            """,
            projectId,
            window,
            interval))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                kinds.Add(new PrivacyKindTotal(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
                masked = reader.GetInt64(3);
            }
        }

        var charted = kinds.Take(MaxSeriesKinds).Select(k => k.Kind).ToHashSet(StringComparer.Ordinal);
        var series = new List<PrivacyPoint>();
        await using (var command = Command(
            connection,
            $"""
            SELECT date_bin(@step, bucket, @origin), kind, sum(masked)::bigint
            FROM privacy_rollups_hour
            WHERE {InWindow}
            GROUP BY 1, 2
            ORDER BY 1, 2
            """,
            projectId,
            window,
            interval))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            DateTimeOffset? at = null;
            var total = 0L;
            var perKind = new Dictionary<string, long>(StringComparer.Ordinal);
            while (await reader.ReadAsync(cancellationToken))
            {
                var bucket = Utc(reader.GetFieldValue<DateTime>(0));
                if (at is { } previous && previous != bucket)
                {
                    series.Add(new PrivacyPoint(previous, total, perKind));
                    total = 0;
                    perKind = new Dictionary<string, long>(StringComparer.Ordinal);
                }

                at = bucket;
                var kind = reader.GetString(1);
                var count = reader.GetInt64(2);
                total += count;
                if (charted.Contains(kind))
                {
                    perKind[kind] = count;
                }
            }

            if (at is { } last)
            {
                series.Add(new PrivacyPoint(last, total, perKind));
            }
        }

        var names = new List<(string Name, long Masked)>();
        await using (var command = Command(
            connection,
            $"""
            SELECT span_name, sum(masked)::bigint
            FROM privacy_rollups_hour
            WHERE {InWindow}
            GROUP BY span_name
            ORDER BY 2 DESC, span_name
            LIMIT {MaxSpanNames}
            """,
            projectId,
            window,
            interval))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                names.Add((reader.GetString(0), reader.GetInt64(1)));
            }
        }

        var byName = names.ToDictionary(n => n.Name, _ => new Dictionary<string, long>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (names.Count > 0)
        {
            await using var command = Command(
                connection,
                $"""
                SELECT span_name, kind, sum(masked)::bigint
                FROM privacy_rollups_hour
                WHERE {InWindow} AND span_name = ANY(@names)
                GROUP BY 1, 2
                ORDER BY 3 DESC, 2
                """,
                projectId,
                window,
                interval);
            command.Parameters.Add(new NpgsqlParameter<string[]>("names", [.. names.Select(n => n.Name)]));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                byName[reader.GetString(0)][reader.GetString(1)] = reader.GetInt64(2);
            }
        }

        return new PrivacyReport(
            window,
            interval,
            masked,
            kinds,
            series,
            [.. names.Select(n => new PrivacySpanName(n.Name, n.Masked, byName[n.Name]))]);
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, string sql, Guid projectId, TimeWindow window, MetricsInterval interval)
    {
#pragma warning disable CA2100 // The SQL is built from constants; every value is a parameter.
        var command = new NpgsqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid>("project", projectId));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("from", window.From.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("to", window.To.UtcDateTime));
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("step", interval.Step));
        command.Parameters.Add(new NpgsqlParameter<DateTime>("origin", Origin));
        return command;
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
