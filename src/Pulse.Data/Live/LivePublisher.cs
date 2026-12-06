using Microsoft.Extensions.Logging;
using Pulse.Core.Ingest;
using Pulse.Core.Live;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Data.Live;

/// <summary>
/// Announces stored traces on the live channel, one message per project, for the
/// API instances to forward to the dashboards watching it (decision 0027). It is
/// fire-and-forget: a lost message only delays a dashboard until its next read,
/// so a Redis hiccup here never fails or slows ingestion.
/// </summary>
public sealed partial class LivePublisher(IConnectionMultiplexer redis, RedisKeys keys, ILogger<LivePublisher> logger)
{
    /// <summary>Announces what a write added to its traces; does nothing for an empty write.</summary>
    public async Task PublishAsync(IReadOnlyList<TraceIncrement> traces)
    {
        ArgumentNullException.ThrowIfNull(traces);
        if (traces.Count == 0)
        {
            return;
        }

        try
        {
            var subscriber = redis.GetSubscriber();
            foreach (var update in LiveUpdates.From(traces))
            {
                await subscriber.PublishAsync(keys.LiveChannel, LiveUpdates.Serialize(update), CommandFlags.FireAndForget);
            }
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or ObjectDisposedException)
        {
            LogNotPublished(logger, exception, traces.Count);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not announce {Traces} traces on the live channel; dashboards see them at their next read")]
    private static partial void LogNotPublished(ILogger logger, Exception exception, int traces);
}
