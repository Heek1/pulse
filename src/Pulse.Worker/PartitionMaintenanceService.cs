using System.Diagnostics;
using Pulse.Data.Feedback;
using Pulse.Data.Ingest;
using Pulse.Data.Partitions;
using Pulse.Data.Sessions;
using Pulse.Hosting.Telemetry;

namespace Pulse.Worker;

/// <summary>
/// Runs <see cref="PartitionManager"/> at start-up and then hourly: creates
/// tomorrow's partitions long before midnight and drops expired ones. The same
/// pass deletes expired dead letters (decision 0041), feedback whose traces are gone
/// (decision 0051) and expired dashboard sessions. A failed run is retried after a minute rather than an hour.
/// </summary>
internal sealed partial class PartitionMaintenanceService(
    PartitionManager partitions,
    DeadLetterStore deadLetters,
    FeedbackStore feedback,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<PartitionMaintenanceService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var succeeded = await RunOnceAsync(stoppingToken);
            await Task.Delay(succeeded ? Interval : RetryInterval, time, stoppingToken);
        }
    }

    /// <summary>One maintenance pass; never throws except on shutdown.</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        // A root span per round, so its database commands are traced (docs/decisions/0034).
        using var activity = PulseTelemetry.Source.StartActivity("pulse.partitions.maintain");
        try
        {
            await partitions.MaintainAsync(cancellationToken);
            await deadLetters.DeleteExpiredAsync(cancellationToken);
            await feedback.DeleteExpiredAsync(cancellationToken);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SessionStore>().DeleteExpiredAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            LogFailed(logger, exception);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Partition maintenance failed; retrying in a minute")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
