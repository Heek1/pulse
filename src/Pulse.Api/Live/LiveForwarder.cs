using Microsoft.AspNetCore.SignalR;
using Pulse.Core.Live;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Api.Live;

/// <summary>
/// Forwards the workers' announcements to this instance's live connections
/// (decision 0027). Every instance hears every message; it keeps only projects
/// one of its connections watches, merges what arrives for each, and sends a
/// project's group at most one message per <see cref="FlushInterval"/>.
/// </summary>
internal sealed partial class LiveForwarder(
    IConnectionMultiplexer redis,
    RedisKeys keys,
    LiveConnections connections,
    IHubContext<LiveHub> hub,
    TimeProvider time,
    ILogger<LiveForwarder> logger) : BackgroundService
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan RetrySubscribe = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private Dictionary<Guid, LiveUpdate> _pending = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var queue = await SubscribeAsync(stoppingToken);
        if (queue is null)
        {
            return;
        }

        try
        {
            queue.OnMessage(message => Receive(message.Message));
            using var timer = new PeriodicTimer(FlushInterval, time);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await FlushAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                await queue.UnsubscribeAsync();
            }
            catch (RedisException)
            {
                // Shutting down with Redis gone; the subscription dies with the connection.
            }
        }
    }

    /// <summary>Takes one message from the channel.</summary>
    internal void Receive(RedisValue message)
    {
        if (!message.HasValue || !LiveUpdates.TryParse((byte[])message!, out var update))
        {
            LogInvalidMessage(logger);
            return;
        }

        if (!connections.IsWatched(update.ProjectId))
        {
            return;
        }

        lock (_lock)
        {
            _pending[update.ProjectId] = _pending.TryGetValue(update.ProjectId, out var known) ? LiveUpdates.Merge(known, update) : update;
        }
    }

    private async Task<ChannelMessageQueue?> SubscribeAsync(CancellationToken stoppingToken)
    {
        // Redis may still be starting; the API serves everything else meanwhile.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                return await redis.GetSubscriber().SubscribeAsync(keys.LiveChannel);
            }
            catch (RedisException exception)
            {
                LogSubscribeFailed(logger, exception);
            }

            try
            {
                await Task.Delay(RetrySubscribe, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        return null;
    }

    private async Task FlushAsync(CancellationToken cancellationToken)
    {
        Dictionary<Guid, LiveUpdate> due;
        lock (_lock)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            due = _pending;
            _pending = [];
        }

        foreach (var update in due.Values)
        {
            try
            {
                await hub.Clients.Group(LiveConnections.Group(update.ProjectId)).SendAsync(LiveHub.TracesMethod, update, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One project's failed send must not stop the others, nor the forwarder.
                LogSendFailed(logger, exception, update.ProjectId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not send a live update for project {ProjectId}")]
    private static partial void LogSendFailed(ILogger logger, Exception exception, Guid projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored a malformed message on the live channel")]
    private static partial void LogInvalidMessage(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not subscribe to the live channel; retrying")]
    private static partial void LogSubscribeFailed(ILogger logger, Exception exception);
}
