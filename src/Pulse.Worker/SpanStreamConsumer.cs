using System.Text.Json;
using Microsoft.Extensions.Options;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Worker;

/// <summary>
/// Moves accepted batches from the ingest stream into PostgreSQL. Entries are
/// read through a consumer group, so several workers share the stream, and are
/// acknowledged — then deleted, keeping the stream's length equal to the
/// backlog that ingest backpressure watches — only after the database commit.
/// An entry that cannot be read at all goes straight to the dead-letter stream.
/// </summary>
internal sealed partial class SpanStreamConsumer(
    IConnectionMultiplexer redis,
    RedisKeys keys,
    SpanBatchWriter writer,
    TimeProvider time,
    IOptions<WorkerOptions> options,
    ILogger<SpanStreamConsumer> logger) : BackgroundService
{
    // Unique per process. Not truncated: container hostnames are short and the PID is often 1.
    private readonly string _consumer = $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        await EnsureGroupAsync();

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
                // Unacknowledged entries stay pending and are retried; never crash the loop.
                LogBatchFailed(logger, exception);
                await Task.Delay(TimeSpan.FromMilliseconds(settings.ErrorDelayMilliseconds), time, stoppingToken);
            }
        }
    }

    /// <summary>Reads, stores and acknowledges one batch of entries; returns how many were handled.</summary>
    internal async Task<int> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var database = redis.GetDatabase();
        var entries = await database.StreamReadGroupAsync(keys.SpanStream, settings.ConsumerGroup, _consumer, StreamPosition.NewMessages, settings.BatchSize);
        if (entries.Length == 0)
        {
            return 0;
        }

        var envelopes = new List<IngestEnvelope>(entries.Length);
        var done = new List<RedisValue>(entries.Length);
        foreach (var entry in entries)
        {
            if (TryRead(entry, out var envelope, out var error))
            {
                envelopes.Add(envelope);
            }
            else
            {
                await DeadLetterAsync(database, entry, error);
            }

            done.Add(entry.Id);
        }

        if (envelopes.Count > 0)
        {
            var result = await writer.WriteAsync(envelopes, cancellationToken);
            LogStored(logger, entries.Length, result.Received, result.Inserted, result.Expired);
        }

        var ids = done.ToArray();
        await database.StreamAcknowledgeAsync(keys.SpanStream, settings.ConsumerGroup, ids);
        await database.StreamDeleteAsync(keys.SpanStream, ids);
        return entries.Length;
    }

    private async Task EnsureGroupAsync()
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

    private async Task DeadLetterAsync(IDatabase database, StreamEntry entry, string error)
    {
        LogDeadLettered(logger, entry.Id.ToString(), error);
        await database.StreamAddAsync(keys.DeadLetterStream,
        [
            new NameValueEntry("id", entry.Id),
            new NameValueEntry("error", error),
            new NameValueEntry("body", entry["body"]),
        ]);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Storing a batch failed; its entries stay pending and will be retried")]
    private static partial void LogBatchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stored {Entries} entries: {Spans} spans, {Inserted} new, {Expired} past retention")]
    private static partial void LogStored(ILogger logger, int entries, int spans, int inserted, int expired);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moved stream entry {EntryId} to the dead-letter stream: {Error}")]
    private static partial void LogDeadLettered(ILogger logger, string entryId, string error);
}
