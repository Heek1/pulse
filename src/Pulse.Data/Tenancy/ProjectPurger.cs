using Microsoft.Extensions.Logging;
using Npgsql;

namespace Pulse.Data.Tenancy;

/// <summary>
/// Removes the telemetry of deleted projects (docs/decisions/0037). Deleting a
/// project removes its relational rows at once (keys, budgets, alert rules and
/// provider keys cascade) and leaves a row in <c>deleted_projects</c>; the
/// partitioned telemetry tables have no foreign key to <c>projects</c>, so their
/// rows go here, a bounded batch per table and pass, each pass in its own short
/// transaction. When a pass finds nothing left, it removes the tombstone too.
/// </summary>
/// <remarks>
/// <para>
/// <c>FOR UPDATE SKIP LOCKED</c> on the tombstone lets several workers run this
/// at once without two of them working on the same project.
/// </para>
/// <para>
/// No span of a deleted project can arrive after its tombstone: the batch writer
/// inserts only spans whose project row it can lock <c>FOR KEY SHARE</c>, and the
/// delete waits for those locks, so every batch that saw the project has committed
/// before the tombstone is visible, and every later batch drops the project's spans.
/// </para>
/// </remarks>
public sealed partial class ProjectPurger(NpgsqlDataSource dataSource, ILogger<ProjectPurger> logger)
{
    /// <summary>Rows removed per table and pass.</summary>
    public const int DefaultBatchSize = 10_000;

    /// <summary>Each telemetry table and the columns that, with <c>project_id</c>, form its primary key.</summary>
    internal static IReadOnlyList<(string Table, string[] Key)> Tables { get; } =
    [
        ("spans", ["trace_id", "span_id", "day", "retention_days"]),
        ("traces", ["trace_id", "day", "retention_days"]),
        ("rollups_minute", ["bucket", "provider", "model"]),
        ("privacy_rollups_hour", ["bucket", "kind", "span_name"]),
        ("prompt_rollups_hour", ["bucket", "prompt_name", "prompt_version", "model"]),
        ("eval_results", ["evaluator_id", "trace_id", "span_id", "day", "retention_days"]),
    ];

    /// <summary>
    /// One pass over the oldest deleted project that no other worker is purging:
    /// removes up to <paramref name="batchSize"/> rows from each telemetry table.
    /// </summary>
    public async Task<PurgePass> PurgeOnceAsync(int batchSize = DefaultBatchSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Guid projectId;
        await using (var claim = new NpgsqlCommand(
            "SELECT project_id FROM deleted_projects ORDER BY deleted_at, project_id LIMIT 1 FOR UPDATE SKIP LOCKED",
            connection,
            transaction))
        {
            if (await claim.ExecuteScalarAsync(cancellationToken) is not Guid claimed)
            {
                await transaction.CommitAsync(cancellationToken);
                return PurgePass.Idle;
            }

            projectId = claimed;
        }

        long removed = 0;
        foreach (var (table, key) in Tables)
        {
            await using var delete = new NpgsqlCommand(DeleteBatchSql(table, key), connection, transaction);
            delete.Parameters.AddWithValue("project", projectId);
            delete.Parameters.AddWithValue("limit", batchSize);
            removed += await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        var finished = removed == 0;
        if (finished)
        {
            await using var forget = new NpgsqlCommand("DELETE FROM deleted_projects WHERE project_id = @project", connection, transaction);
            forget.Parameters.AddWithValue("project", projectId);
            await forget.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        if (finished)
        {
            LogFinished(logger, projectId);
        }
        else
        {
            LogRemoved(logger, removed, projectId);
        }

        return new PurgePass(projectId, removed, finished);
    }

    /// <summary>
    /// Deletes one batch through the primary key, so both the lookup and the delete
    /// use the index that starts with <c>project_id</c>. Table and column names are
    /// the constants above, never input.
    /// </summary>
    internal static string DeleteBatchSql(string table, string[] key)
    {
        var columns = string.Join(", ", key);
        var match = string.Join(" AND ", key.Select(column => $"t.{column} = doomed.{column}"));
        return $"""
            DELETE FROM {table} AS t
            USING (SELECT {columns} FROM {table} WHERE project_id = @project LIMIT @limit) AS doomed
            WHERE t.project_id = @project AND {match}
            """;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Removed {Rows} telemetry rows of deleted project {ProjectId}")]
    private static partial void LogRemoved(ILogger logger, long rows, Guid projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "All telemetry of deleted project {ProjectId} is gone")]
    private static partial void LogFinished(ILogger logger, Guid projectId);
}

/// <summary>What one <see cref="ProjectPurger.PurgeOnceAsync"/> pass did.</summary>
/// <param name="ProjectId">The deleted project it worked on, or <see langword="null"/> if none was waiting.</param>
/// <param name="RowsRemoved">Telemetry rows removed in this pass.</param>
/// <param name="Finished">Nothing of the project was left, and its tombstone is gone.</param>
public readonly record struct PurgePass(Guid? ProjectId, long RowsRemoved, bool Finished)
{
    /// <summary>No deleted project was waiting (or every one is being purged by another worker).</summary>
    public static PurgePass Idle { get; } = new(null, 0, false);

    /// <summary>Whether a pass found nothing to do.</summary>
    public bool IsIdle => ProjectId is null;
}
