using Npgsql;
using NpgsqlTypes;
using Pulse.Core.Ingest;

namespace Pulse.Data.Ingest;

/// <summary>How <see cref="DeadLetterStore.AddAsync"/> handled an entry.</summary>
public enum DeadLetterOutcome
{
    /// <summary>Kept, with its body, for the project's owners.</summary>
    Stored,

    /// <summary>Already kept: the entry was moved once before (a worker stopped before acknowledging it).</summary>
    AlreadyStored,

    /// <summary>The project already keeps <see cref="DeadLetters.MaxPerProject"/>; only counted.</summary>
    OverLimit,

    /// <summary>No project, or a project deleted in the meantime: nothing is kept.</summary>
    NoProject,
}

/// <summary>A stream entry to keep as a dead letter.</summary>
/// <param name="EntryId">The ingest stream entry id.</param>
/// <param name="ProjectId">The project the API recorded on the entry, if it can be read.</param>
/// <param name="Error">Why it failed.</param>
/// <param name="Failures">Data failures counted before it was moved.</param>
/// <param name="Body">The entry's body, as the API wrote it.</param>
public sealed record DeadLetterEntry(string EntryId, Guid? ProjectId, string Error, int Failures, ReadOnlyMemory<byte> Body);

/// <summary>
/// Keeps the stream entries the workers could not store, per project, for the
/// project's owners to see and retry (docs/decisions/0041).
/// </summary>
public sealed class DeadLetterStore(NpgsqlDataSource dataSource, TimeProvider time)
{
    private const string InsertSql = """
        INSERT INTO dead_letters (id, project_id, entry_id, error, failures, body, received_at, spans, traces, span_names, failed_at, expires_at)
        SELECT @id, @project, @entry, @error, @failures, @body, @received, @spans, @traces, @names, @now, @expires
        WHERE (SELECT count(*) FROM dead_letters WHERE project_id = @project) < @cap
        ON CONFLICT (entry_id) DO NOTHING
        """;

    private const string OverflowSql = """
        INSERT INTO dead_letter_overflow (project_id, count, first_at, last_at) VALUES (@project, 1, @now, @now)
        ON CONFLICT (project_id) DO UPDATE SET count = dead_letter_overflow.count + 1, last_at = excluded.last_at
        """;

    /// <summary>
    /// Keeps one entry under its project, unless the project already keeps
    /// <see cref="DeadLetters.MaxPerProject"/> (then it is counted) or no longer
    /// exists. Safe to call twice for the same entry.
    /// </summary>
    public async Task<DeadLetterOutcome> AddAsync(DeadLetterEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrEmpty(entry.EntryId);

        var summary = DeadLetters.Summarize(entry.Body.Span);
        if ((entry.ProjectId ?? summary?.ProjectId) is not { } project || project == Guid.Empty)
        {
            return DeadLetterOutcome.NoProject;
        }

        var now = time.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Locked so the project cannot be deleted half-way; deleting it removes its dead letters.
        short retention;
        await using (var lookup = new NpgsqlCommand("SELECT retention_days FROM projects WHERE id = @project FOR KEY SHARE", connection, transaction))
        {
            lookup.Parameters.AddWithValue("project", project);
            if (await lookup.ExecuteScalarAsync(cancellationToken) is not short days)
            {
                await transaction.CommitAsync(cancellationToken);
                return DeadLetterOutcome.NoProject;
            }

            retention = days;
        }

        var received = summary?.ReceivedAt.ToUniversalTime();
        var outcome = await InsertAsync(connection, transaction, entry, project, summary, received, now,
            DeadLetters.ExpiresAt(received ?? now, summary?.RetentionDays ?? retention), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    /// <summary>Deletes dead letters past their expiry, and counts of ones not kept that are older than the longest a dead letter is kept.</summary>
    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        await using var batch = dataSource.CreateBatch();
        var letters = new NpgsqlBatchCommand("DELETE FROM dead_letters WHERE expires_at <= @now");
        letters.Parameters.AddWithValue("now", now);
        var counts = new NpgsqlBatchCommand("DELETE FROM dead_letter_overflow WHERE last_at <= @before");
        counts.Parameters.AddWithValue("before", now - DeadLetters.MaxKeep);
        batch.BatchCommands.Add(letters);
        batch.BatchCommands.Add(counts);
        await batch.ExecuteNonQueryAsync(cancellationToken);
        return letters.RecordsAffected;
    }

    private static async Task<DeadLetterOutcome> InsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DeadLetterEntry entry,
        Guid project,
        DeadLetterSummary? summary,
        DateTimeOffset? received,
        DateTimeOffset now,
        DateTimeOffset expires,
        CancellationToken cancellationToken)
    {
        await using (var insert = new NpgsqlCommand(InsertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7(now));
            insert.Parameters.AddWithValue("project", project);
            insert.Parameters.AddWithValue("entry", entry.EntryId);
            insert.Parameters.AddWithValue("error", DeadLetters.StoredError(entry.Error));
            insert.Parameters.AddWithValue("failures", Math.Max(0, entry.Failures));
            insert.Parameters.Add(new NpgsqlParameter("body", NpgsqlDbType.Bytea) { Value = entry.Body.ToArray() });
            insert.Parameters.Add(new NpgsqlParameter("received", NpgsqlDbType.TimestampTz) { Value = received is { } at ? at : DBNull.Value });
            insert.Parameters.AddWithValue("spans", summary?.Spans ?? 0);
            insert.Parameters.AddWithValue("traces", summary?.Traces ?? 0);
            insert.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = summary?.Names.ToArray() ?? [] });
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("expires", expires);
            insert.Parameters.AddWithValue("cap", (long)DeadLetters.MaxPerProject);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                return DeadLetterOutcome.Stored;
            }
        }

        await using (var known = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM dead_letters WHERE entry_id = @entry)", connection, transaction))
        {
            known.Parameters.AddWithValue("entry", entry.EntryId);
            if (await known.ExecuteScalarAsync(cancellationToken) is true)
            {
                return DeadLetterOutcome.AlreadyStored;
            }
        }

        await using var overflow = new NpgsqlCommand(OverflowSql, connection, transaction);
        overflow.Parameters.AddWithValue("project", project);
        overflow.Parameters.AddWithValue("now", now);
        await overflow.ExecuteNonQueryAsync(cancellationToken);
        return DeadLetterOutcome.OverLimit;
    }
}
