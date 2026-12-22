using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Feedback;
using Pulse.Core.Query;
using Pulse.Core.Retention;
using Pulse.Data.Ingest;

namespace Pulse.Data.Feedback;

/// <summary>
/// Keeps what people thought of traces (docs/decisions/0051): at most one feedback
/// per trace, stored under the trace's own storage day and retention, whether or
/// not the trace has arrived yet, and deleted with that day's traces.
/// </summary>
public sealed class FeedbackStore(NpgsqlDataSource dataSource, TraceDayAssigner assigner, TimeProvider time)
{
    // Locking the project keeps a concurrent delete from racing the foreign key: once it is gone, nothing is stored.
    private const string UpsertSql = """
        INSERT INTO trace_feedback (project_id, trace_id, retention_days, day, rating, comment, rated_at)
        SELECT p.id, @trace, @retention, @day, @rating, @comment, @now
        FROM projects p
        WHERE p.id = @project
        FOR KEY SHARE
        ON CONFLICT (project_id, trace_id) DO UPDATE
        SET retention_days = excluded.retention_days, day = excluded.day, rating = excluded.rating,
            comment = excluded.comment, rated_at = excluded.rated_at
        """;

    /// <summary>
    /// Stores, replaces or (without a rating) removes the feedback on a trace of
    /// <paramref name="projectId"/>. Safe to repeat.
    /// </summary>
    /// <param name="projectId">The project of the API key the feedback came with.</param>
    /// <param name="retentionDays">The project's retention, for a trace nobody has seen yet.</param>
    /// <param name="feedback">The checked feedback.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async Task SaveAsync(Guid projectId, short retentionDays, NewFeedback feedback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feedback);

        if (feedback.Rating is not { } rating)
        {
            await using var delete = dataSource.CreateCommand("DELETE FROM trace_feedback WHERE project_id = @project AND trace_id = @trace");
            delete.Parameters.AddWithValue("project", projectId);
            delete.Parameters.AddWithValue("trace", feedback.TraceId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        var stored = await FindTraceAsync(projectId, retentionDays, feedback.TraceId, cancellationToken);
        await using var upsert = dataSource.CreateCommand(UpsertSql);
        upsert.Parameters.AddWithValue("project", projectId);
        upsert.Parameters.AddWithValue("trace", feedback.TraceId);
        upsert.Parameters.AddWithValue("retention", stored.RetentionDays);
        upsert.Parameters.AddWithValue("day", stored.Day);
        upsert.Parameters.AddWithValue("rating", (short)rating);
        upsert.Parameters.Add(new NpgsqlParameter("comment", NpgsqlDbType.Varchar) { Value = (object?)feedback.Comment ?? DBNull.Value });
        upsert.Parameters.AddWithValue("now", time.GetUtcNow());
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Deletes the feedback of storage days whose traces are no longer kept.</summary>
    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default)
    {
        var today = Today();
        await using var batch = dataSource.CreateBatch();
        foreach (var days in RetentionPolicy.AllowedDays)
        {
            var delete = new NpgsqlBatchCommand("DELETE FROM trace_feedback WHERE retention_days = @retention AND day < @oldest");
            delete.Parameters.AddWithValue("retention", days);
            delete.Parameters.AddWithValue("oldest", RetentionPolicy.OldestKeptDay(today, days));
            batch.BatchCommands.Add(delete);
        }

        return await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Where the trace is stored. Redis remembers it for two days after the trace's
    /// first span, which covers nearly every click; after that its row says so. A
    /// trace that has neither gets its assignment now, and keeps it when it arrives.
    /// </summary>
    private async Task<TraceAssignment> FindTraceAsync(Guid projectId, short retentionDays, Guid traceId, CancellationToken cancellationToken)
    {
        if (await assigner.FindAsync(projectId, traceId) is { } remembered)
        {
            return remembered;
        }

        var today = Today();
        await using (var lookup = dataSource.CreateCommand(
            """
            SELECT day, retention_days FROM traces
            WHERE project_id = @project AND trace_id = @trace AND day >= @oldest
            ORDER BY day DESC
            LIMIT 1
            """))
        {
            lookup.Parameters.AddWithValue("project", projectId);
            lookup.Parameters.AddWithValue("trace", traceId);
            lookup.Parameters.AddWithValue("oldest", today.AddDays(-(int)TimeWindow.MaxLength.TotalDays));
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return new TraceAssignment(reader.GetFieldValue<DateOnly>(0), reader.GetInt16(1));
            }
        }

        var assigned = await assigner.AssignAsync([(projectId, traceId, new TraceAssignment(today, retentionDays))]);
        return assigned[(projectId, traceId)];
    }

    private DateOnly Today() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
}
