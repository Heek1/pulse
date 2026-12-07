using System.Diagnostics;
using Pulse.Core.Alerts;
using Pulse.Data.Alerts;
using Pulse.Hosting.Telemetry;

namespace Pulse.Worker;

/// <summary>
/// Evaluates every enabled alert rule every <see cref="AlertRules.EvaluateEvery"/>
/// (docs/decisions/0028). Several workers may run it at once: each claims
/// different rules.
/// </summary>
internal sealed partial class AlertEvaluationService(AlertEvaluator evaluator, TimeProvider time, ILogger<AlertEvaluationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(stoppingToken);
            await Task.Delay(AlertRules.EvaluateEvery, time, stoppingToken);
        }
    }

    /// <summary>One round; never throws except on shutdown.</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        // A root span per round, so its database commands are traced (docs/decisions/0034).
        using var activity = PulseTelemetry.Source.StartActivity("pulse.alerts.evaluate");
        try
        {
            await evaluator.RunAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            LogFailed(logger, exception);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Alert evaluation round failed; retrying in 30 seconds")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
