using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pulse.Core.Retention;

namespace Pulse.Data.Partitions;

/// <summary>
/// Keeps the partition tree of <c>traces</c>, <c>spans</c> and <c>eval_results</c> in shape:
/// <code>
/// spans                       PARTITION BY LIST (retention_days)
/// └─ spans_r30                PARTITION BY RANGE (day)
///    ├─ spans_r30_20261201    FOR VALUES FROM ('2026-12-01') TO ('2026-12-02')
///    └─ …
/// </code>
/// It creates daily partitions a few days ahead and drops the ones a retention
/// class no longer keeps. Safe to run concurrently from several workers: a
/// PostgreSQL advisory lock lets one instance work while the others skip.
/// </summary>
public sealed partial class PartitionManager(NpgsqlDataSource dataSource, TimeProvider time, ILogger<PartitionManager> logger)
{
    /// <summary>Partitioned tables, in the order they are maintained.</summary>
    public static IReadOnlyList<string> Tables { get; } = ["traces", "spans", "eval_results"];

    /// <summary>Daily partitions are created this many days ahead of today (UTC).</summary>
    public const int DaysAhead = 2;

    /// <summary>
    /// The day before today is always ensured as well, so a worker that
    /// assigned yesterday's storage day just before midnight can still write.
    /// </summary>
    public const int DaysBehind = 1;

    /// <summary>Arbitrary, stable key for <c>pg_try_advisory_lock</c> ("Puls" in ASCII).</summary>
    internal const long AdvisoryLockKey = 0x50756C73;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _known = new(StringComparer.Ordinal);

    /// <summary>Name of the retention-class partition, e.g. <c>spans_r30</c>.</summary>
    public static string ClassPartition(string table, int retentionDays) =>
        $"{table}_r{retentionDays.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Name of a daily partition, e.g. <c>spans_r30_20261201</c>.</summary>
    public static string DailyPartition(string table, int retentionDays, DateOnly day) =>
        $"{ClassPartition(table, retentionDays)}_{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Creates missing partitions and drops expired ones. Returns what changed,
    /// or <see cref="PartitionChanges.Skipped"/> if another instance holds the lock.
    /// </summary>
    public async Task<PartitionChanges> MaintainAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        if (!await TryLockAsync(connection, cancellationToken))
        {
            LogSkipped(logger);
            return PartitionChanges.Skipped;
        }

        try
        {
            // Partition DDL briefly locks the parent; never wait long for it.
            await ExecuteAsync(connection, "SET lock_timeout = '5s'", cancellationToken);

            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            var created = 0;
            var dropped = 0;

            foreach (var table in Tables)
            {
                foreach (var days in RetentionPolicy.AllowedDays)
                {
                    created += await EnsureClassPartitionAsync(connection, table, days, cancellationToken);
                    for (var day = today.AddDays(-DaysBehind); day <= today.AddDays(DaysAhead); day = day.AddDays(1))
                    {
                        created += await EnsureDailyPartitionAsync(connection, table, days, day, cancellationToken);
                    }

                    dropped += await DropExpiredAsync(connection, table, days, RetentionPolicy.OldestKeptDay(today, days), cancellationToken);
                }
            }

            LogMaintained(logger, created, dropped);
            return new PartitionChanges(created, dropped);
        }
        finally
        {
            await ExecuteAsync(connection, $"SELECT pg_advisory_unlock({AdvisoryLockKey})", CancellationToken.None);
        }
    }

    /// <summary>
    /// Makes sure the partitions for the given storage days exist. The writer calls
    /// this before every batch, so a worker catching up on a backlog older than
    /// the maintenance window never fails on a missing partition. Known partitions
    /// are remembered, so the common case costs nothing.
    /// </summary>
    public async Task EnsureDailyPartitionsAsync(IEnumerable<(short RetentionDays, DateOnly Day)> days, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(days);
        var missing = days.Distinct().Where(d => !_known.ContainsKey(DailyPartition("spans", d.RetentionDays, d.Day))).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await ExecuteAsync(connection, "SET lock_timeout = '5s'", cancellationToken);
        foreach (var (retention, day) in missing)
        {
            if (!RetentionPolicy.IsAllowed(retention))
            {
                throw new ArgumentOutOfRangeException(nameof(days), retention, "Not an allowed retention period.");
            }

            foreach (var table in Tables)
            {
                await IgnoreConcurrentCreateAsync(() => EnsureClassPartitionAsync(connection, table, retention, cancellationToken));
                await IgnoreConcurrentCreateAsync(() => EnsureDailyPartitionAsync(connection, table, retention, day, cancellationToken));
            }

            _known[DailyPartition("spans", retention, day)] = true;
        }
    }

    // Another worker may create the same partition between our check and our CREATE.
    private static async Task IgnoreConcurrentCreateAsync(Func<Task<int>> create)
    {
        try
        {
            await create();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DuplicateTable)
        {
        }
    }

    private static async Task<bool> TryLockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_try_advisory_lock({AdvisoryLockKey})", connection);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<int> EnsureClassPartitionAsync(NpgsqlConnection connection, string table, short days, CancellationToken cancellationToken)
    {
        var name = ClassPartition(table, days);
        if (await ExistsAsync(connection, name, cancellationToken))
        {
            return 0;
        }

        await ExecuteAsync(
            connection,
            $"""CREATE TABLE IF NOT EXISTS "{name}" PARTITION OF "{table}" FOR VALUES IN ({days.ToString(CultureInfo.InvariantCulture)}) PARTITION BY RANGE (day)""",
            cancellationToken);
        return 1;
    }

    private static async Task<int> EnsureDailyPartitionAsync(NpgsqlConnection connection, string table, short days, DateOnly day, CancellationToken cancellationToken)
    {
        var name = DailyPartition(table, days, day);
        if (await ExistsAsync(connection, name, cancellationToken))
        {
            return 0;
        }

        var from = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await ExecuteAsync(
            connection,
            $"""CREATE TABLE IF NOT EXISTS "{name}" PARTITION OF "{ClassPartition(table, days)}" FOR VALUES FROM ('{from}') TO ('{to}')""",
            cancellationToken);
        return 1;
    }

    private static async Task<int> DropExpiredAsync(NpgsqlConnection connection, string table, short days, DateOnly oldestKept, CancellationToken cancellationToken)
    {
        var parent = ClassPartition(table, days);
        var pattern = DailyNamePattern();
        var dropped = 0;

        foreach (var child in await ListChildrenAsync(connection, parent, cancellationToken))
        {
            var match = pattern.Match(child);
            if (!match.Success
                || !string.Equals(match.Groups["parent"].Value, parent, StringComparison.Ordinal)
                || !DateOnly.TryParseExact(match.Groups["day"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || day >= oldestKept)
            {
                continue;
            }

            await ExecuteAsync(connection, $"""DROP TABLE IF EXISTS "{child}" """, cancellationToken);
            dropped++;
        }

        return dropped;
    }

    private static async Task<List<string>> ListChildrenAsync(NpgsqlConnection connection, string parent, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT child.relname
            FROM pg_catalog.pg_inherits AS i
            JOIN pg_catalog.pg_class AS child ON child.oid = i.inhrelid
            JOIN pg_catalog.pg_class AS parent ON parent.oid = i.inhparent
            WHERE parent.relname = @parent AND parent.relnamespace = current_schema()::regnamespace
            """,
            connection);
        command.Parameters.AddWithValue("parent", parent);

        var children = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            children.Add(reader.GetString(0));
        }

        return children;
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection);
        command.Parameters.AddWithValue("name", $"\"{name}\"");
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        // Identifiers are built only from fixed table names, allowed retention
        // values and formatted dates — never from external input.
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex("^(?<parent>[a-z]+_r[0-9]+)_(?<day>[0-9]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex DailyNamePattern();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Partition maintenance skipped: another instance holds the lock")]
    private static partial void LogSkipped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Partition maintenance: {Created} created, {Dropped} dropped")]
    private static partial void LogMaintained(ILogger logger, int created, int dropped);
}

/// <summary>What one maintenance run changed.</summary>
/// <param name="Created">Partitions created.</param>
/// <param name="Dropped">Expired daily partitions dropped.</param>
public sealed record PartitionChanges(int Created, int Dropped)
{
    /// <summary>Another instance was maintaining partitions; nothing was done.</summary>
    public static PartitionChanges Skipped { get; } = new(-1, -1);

    /// <summary>Whether this run was skipped.</summary>
    public bool WasSkipped => Created < 0;
}
