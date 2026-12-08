using System.Diagnostics;
using Pulse.Data.Tenancy;
using Pulse.Hosting.Telemetry;

namespace Pulse.Worker;

/// <summary>
/// Drives <see cref="ProjectPurger"/>: while a deleted project still has telemetry,
/// it runs pass after pass; when none is waiting, it looks again every 30 seconds.
/// A failed pass is retried after a minute (docs/decisions/0037).
/// </summary>
internal sealed partial class ProjectPurgeService(ProjectPurger purger, TimeProvider time, ILogger<ProjectPurgeService> logger) : BackgroundService
{
    internal static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var next = await RunOnceAsync(stoppingToken);
            if (next > TimeSpan.Zero)
            {
                await Task.Delay(next, time, stoppingToken);
            }
        }
    }

    /// <summary>One pass; returns how long to wait before the next. Never throws except on shutdown.</summary>
    internal async Task<TimeSpan> RunOnceAsync(CancellationToken cancellationToken)
    {
        // A root span per pass, so its database commands are traced (docs/decisions/0034).
        using var activity = PulseTelemetry.Source.StartActivity("pulse.projects.purge");
        try
        {
            var pass = await purger.PurgeOnceAsync(cancellationToken: cancellationToken);
            activity?.SetTag("pulse.purge.rows", pass.RowsRemoved);
            return pass.IsIdle ? IdleInterval : TimeSpan.Zero;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            LogFailed(logger, exception);
            return RetryInterval;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Removing the telemetry of a deleted project failed; retrying in a minute")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
