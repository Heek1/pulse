using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.Data.Live;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Worker;

/// <summary>
/// Moves accepted batches from the ingest stream into PostgreSQL (decision 0011).
/// <list type="bullet">
/// <item>Entries are read through a consumer group, so several workers share the
/// stream, and acknowledged — then deleted, keeping the stream's length equal to
/// the backlog ingest backpressure watches — only after the database commit.</item>
/// <item>Entries left pending by a crashed worker are taken over with
/// <c>XAUTOCLAIM</c> once idle for <see cref="WorkerOptions.ClaimIdleMilliseconds"/>.</item>
/// <item>When a batch fails because of its data, its entries are retried one by
/// one so a single bad entry cannot hold back the others; an entry that fails
/// <see cref="WorkerOptions.MaxFailures"/> times becomes a dead letter of its
/// project (decision 0041). Transient failures (database or Redis unreachable)
/// are never counted, so an outage cannot turn good data into dead letters
/// (decision 0012).</item>
/// </list>
/// </summary>
internal sealed partial class SpanStreamConsumer(
    IConnectionMultiplexer redis,
    RedisKeys keys,
    ISpanBatchWriter writer,
    DeadLetterStore deadLetters,
    LivePublisher live,
    WorkerMetrics metrics,
    TimeProvider time,
    IOptions<WorkerOptions> options,
    ILogger<SpanStreamConsumer> logger) : BackgroundService
{
    private static readonly TimeSpan FailureMemory = TimeSpan.FromDays(1);

    // Unique per process. Not truncated: container hostnames are short and the PID is often 1.
    private readonly string _consumer = $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        await EnsureGroupAsync();
        try
        {
            await MoveOldDeadLettersAsync(stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // What is left stays in Redis; the next start tries again.
            LogOldDeadLettersFailed(logger, exception);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessNextAsync(stoppingToken) == 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(settings.IdleDelayMilliseconds), time, stoppingToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Unacknowledged entries stay pending and are taken over later; never crash the loop.
                LogBatchFailed(logger, exception);
                await Task.Delay(TimeSpan.FromMilliseconds(settings.ErrorDelayMilliseconds), time, stoppingToken);
            }
        }
    }

    /// <summary>Creates the consumer group if it does not exist yet.</summary>
    internal async Task EnsureGroupAsync()
    {
        try
        {
            // From the beginning, so batches accepted before the first worker started are not lost.
            await redis.GetDatabase().StreamCreateConsumerGroupAsync(keys.SpanStream, options.Value.ConsumerGroup, StreamPosition.Beginning, createStream: true);
        }
        catch (RedisServerException exception) when (exception.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal))
        {
            // Another worker created it.
        }
    }

    /// <summary>
    /// Moves the dead letters an older version left in the Redis stream
    /// <c>spans:dead</c> into PostgreSQL, under the same rules as new ones, and
    /// removes each from Redis once it is handled (decision 0041). Returns how
    /// many entries it handled.
    /// </summary>
    internal async Task<int> MoveOldDeadLettersAsync(CancellationToken cancellationToken)
    {
        var database = redis.GetDatabase();
        var moved = 0;
        while (true)
        {
            var entries = await database.StreamRangeAsync(keys.DeadLetterStream, "-", "+", count: 100);
            if (entries.Length == 0)
            {
                return moved;
            }

            foreach (var entry in entries)
            {
                var original = entry["id"];
                var failures = entry["failures"];
                var outcome = await deadLetters.AddAsync(
                    new DeadLetterEntry(
                        original.IsNullOrEmpty ? entry.Id.ToString() : original.ToString(),
                        null, // older versions did not copy the project: it is read from the body
                        entry["error"].IsNull ? string.Empty : entry["error"].ToString(),
                        failures.TryParse(out int count) ? count : 0,
                        (byte[]?)entry["body"] ?? []),
                    cancellationToken);
                metrics.DeadLettered(outcome);
                await database.StreamDeleteAsync(keys.DeadLetterStream, [entry.Id]);
                moved++;
            }
        }
    }

    /// <summary>
    /// Takes over abandoned entries, reads new ones, stores them and acknowledges
    /// what is done. Returns how many entries were handled. Throws on transient
    /// failures, leaving the entries pending.
    /// </summary>
    internal async Task<int> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var database = redis.GetDatabase();

        var claimed = await database.StreamAutoClaimAsync(
            keys.SpanStream, settings.ConsumerGroup, _consumer, settings.ClaimIdleMilliseconds, "0-0", settings.BatchSize);
        var entries = claimed.ClaimedEntries.Where(e => !e.IsNull).ToList();
        if (entries.Count < settings.BatchSize)
        {
            entries.AddRange(await database.StreamReadGroupAsync(
                keys.SpanStream, settings.ConsumerGroup, _consumer, StreamPosition.NewMessages, settings.BatchSize - entries.Count));
        }

        if (entries.Count == 0)
        {
            return 0;
        }

        var failures = await database.HashGetAsync(keys.FailureCounts, [.. entries.Select(e => e.Id)]);
        var done = new List<RedisValue>(entries.Count);
        var batch = new List<(StreamEntry Entry, IngestEnvelope Envelope)>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var failed = failures[i].IsNull ? 0 : (int)failures[i];
            if (failed >= settings.MaxFailures)
            {
                await DeadLetterAsync(entry, $"Failed {failed} times.", failed, cancellationToken);
                done.Add(entry.Id);
            }
            else if (TryRead(entry, out var envelope, out var error))
            {
                batch.Add((entry, envelope));
            }
            else
            {
                await DeadLetterAsync(entry, error, failed, cancellationToken);
                done.Add(entry.Id);
            }
        }

        try
        {
            if (batch.Count > 0)
            {
                await StoreAsync(database, batch, done, settings, cancellationToken);
            }
        }
        finally
        {
            // Acknowledge whatever is finished even when a transient error interrupts the rest.
            if (done.Count > 0)
            {
                var ids = done.ToArray();
                await database.StreamAcknowledgeAsync(keys.SpanStream, settings.ConsumerGroup, ids);
                await database.StreamDeleteAsync(keys.SpanStream, ids);
                await database.HashDeleteAsync(keys.FailureCounts, ids);
            }
        }

        return entries.Count;
    }

    private async Task StoreAsync(
        IDatabase database,
        List<(StreamEntry Entry, IngestEnvelope Envelope)> batch,
        List<RedisValue> done,
        WorkerOptions settings,
        CancellationToken cancellationToken)
    {
        try
        {
            var started = time.GetTimestamp();
            var result = await writer.WriteAsync([.. batch.Select(b => b.Envelope)], cancellationToken);
            metrics.Stored(result, time.GetElapsedTime(started));
            LogStored(logger, batch.Count, result.Received, result.Inserted, result.Expired);
            done.AddRange(batch.Select(b => b.Entry.Id));
            await live.PublishAsync(result.Traces);
            return;
        }
        catch (Exception exception) when (IsTransient(exception))
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException && batch.Count > 1)
        {
            // Something in the batch is bad; find out which entry by storing them one at a time.
            LogIsolating(logger, exception, batch.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await RecordFailureAsync(database, batch[0].Entry, exception, done, settings, cancellationToken);
            return;
        }

        foreach (var (entry, envelope) in batch)
        {
            try
            {
                var started = time.GetTimestamp();
                var result = await writer.WriteAsync([envelope], cancellationToken);
                metrics.Stored(result, time.GetElapsedTime(started));
                done.Add(entry.Id);
                await live.PublishAsync(result.Traces);
            }
            catch (Exception exception) when (IsTransient(exception))
            {
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await RecordFailureAsync(database, entry, exception, done, settings, cancellationToken);
            }
        }
    }

    // Counts a data failure; at the limit the entry becomes a dead letter,
    // otherwise it stays pending and is retried once another worker (or this one) claims it.
    private async Task RecordFailureAsync(
        IDatabase database, StreamEntry entry, Exception exception, List<RedisValue> done, WorkerOptions settings, CancellationToken cancellationToken)
    {
        var failed = (int)await database.HashIncrementAsync(keys.FailureCounts, entry.Id);
        await database.KeyExpireAsync(keys.FailureCounts, FailureMemory);
        LogEntryFailed(logger, exception, entry.Id.ToString(), failed, settings.MaxFailures);

        if (failed >= settings.MaxFailures)
        {
            await DeadLetterAsync(entry, $"{exception.GetType().Name}: {exception.Message}", failed, cancellationToken);
            done.Add(entry.Id);
        }
    }

    private static bool IsTransient(Exception exception) => exception switch
    {
        PostgresException => false, // the server answered: the problem is the data or the schema
        NpgsqlException { IsTransient: true } => true,
        NpgsqlException { InnerException: SocketException or IOException or TimeoutException } => true,
        RedisConnectionException or RedisTimeoutException or TimeoutException or SocketException => true,
        _ => false,
    };

    private static bool TryRead(StreamEntry entry, out IngestEnvelope envelope, out string error)
    {
        envelope = null!;
        error = string.Empty;
        try
        {
            if (entry["v"] != SpanStreamProducer.EntryVersion)
            {
                error = $"Unsupported entry version '{entry["v"]}'.";
                return false;
            }

            var body = (byte[]?)entry["body"];
            var parsed = body is null ? null : JsonSerializer.Deserialize<IngestEnvelope>(body, IngestJson.Envelope);
            if (parsed is null || parsed.Version != IngestEnvelope.CurrentVersion || parsed.Spans.Count == 0)
            {
                error = "Missing or unsupported envelope.";
                return false;
            }

            envelope = parsed;
            return true;
        }
        catch (JsonException exception)
        {
            error = $"Unreadable envelope: {exception.Message}";
            return false;
        }
    }

    // Keeps the entry for its project's owners (decision 0041). Throws on a transient
    // database failure, so the entry stays pending and is moved on a later attempt.
    private async Task DeadLetterAsync(StreamEntry entry, string error, int failures, CancellationToken cancellationToken)
    {
        var project = entry["project"];
        var outcome = await deadLetters.AddAsync(
            new DeadLetterEntry(
                entry.Id.ToString(),
                Guid.TryParseExact(project.IsNull ? null : project.ToString(), "N", out var projectId) ? projectId : null,
                error,
                failures,
                (byte[]?)entry["body"] ?? []),
            cancellationToken);
        metrics.DeadLettered(outcome);
        LogDeadLettered(logger, entry.Id.ToString(), outcome, error);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Storing a batch failed; its entries stay pending and will be retried")]
    private static partial void LogBatchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A batch of {Count} entries failed; storing them one by one to isolate the cause")]
    private static partial void LogIsolating(ILogger logger, Exception exception, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream entry {EntryId} failed ({Failures} of {MaxFailures})")]
    private static partial void LogEntryFailed(ILogger logger, Exception exception, string entryId, int failures, int maxFailures);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stored {Entries} entries: {Spans} spans, {Inserted} new, {Expired} past retention")]
    private static partial void LogStored(ILogger logger, int entries, int spans, int inserted, int expired);

    [LoggerMessage(Level = LogLevel.Error, Message = "Gave up on stream entry {EntryId} ({Outcome}): {Error}")]
    private static partial void LogDeadLettered(ILogger logger, string entryId, DeadLetterOutcome outcome, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Moving the dead letters of an older version out of Redis failed; the next start tries again")]
    private static partial void LogOldDeadLettersFailed(ILogger logger, Exception exception);
}
