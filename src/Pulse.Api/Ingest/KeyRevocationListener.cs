using Pulse.Data.ApiKeys;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// Hears revoked keys and deleted projects announced by any API instance, and
/// drops them from this instance's key cache, so they stop working at once
/// rather than within the cache time (docs/decisions/0037).
/// </summary>
internal sealed partial class KeyRevocationListener(
    IConnectionMultiplexer redis,
    RedisKeys keys,
    ApiKeyAuthenticator authenticator,
    TimeProvider time,
    ILogger<KeyRevocationListener> logger) : BackgroundService
{
    private static readonly TimeSpan RetrySubscribe = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Redis may still be starting; until the subscription holds, revoked
        // keys stop within the cache time, as they did before.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var queue = await redis.GetSubscriber().SubscribeAsync(keys.KeyRevocationChannel);
                queue.OnMessage(message => Receive(message.Message));
                return;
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
                return;
            }
        }
    }

    /// <summary>Takes one message from the channel.</summary>
    internal void Receive(RedisValue message)
    {
        if (KeyRevocation.TryParse(message.HasValue ? message.ToString() : null, out var revocation))
        {
            authenticator.Forget(revocation);
        }
        else
        {
            LogInvalidMessage(logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored a malformed message on the key revocation channel")]
    private static partial void LogInvalidMessage(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not subscribe to the key revocation channel; retrying")]
    private static partial void LogSubscribeFailed(ILogger logger, Exception exception);
}
