using Pulse.Data.Alerts;

namespace Pulse.Worker;

/// <summary>
/// Drains the webhook outbox (docs/decisions/0028): a full batch is followed
/// at once by the next, otherwise the loop waits <see cref="Interval"/>.
/// </summary>
internal sealed partial class WebhookDeliveryService(WebhookDeliveries deliveries, TimeProvider time, ILogger<WebhookDeliveryService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var attempted = await RunOnceAsync(stoppingToken);
            if (attempted < WebhookDeliveries.BatchSize)
            {
                await Task.Delay(Interval, time, stoppingToken);
            }
        }
    }

    /// <summary>One round; returns how many deliveries were attempted, or 0 when the round failed.</summary>
    internal async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await deliveries.RunAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook delivery round failed; retrying in 5 seconds")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
