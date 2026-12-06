using Pulse.Core.Budgets;
using Pulse.Data.Budgets;

namespace Pulse.Worker;

/// <summary>
/// Evaluates every budget every <see cref="GuardState.RefreshEverySeconds"/> seconds
/// and publishes the guard states the SDK reads (docs/decisions/0026). Several
/// workers may run it at once: they write the same values.
/// </summary>
internal sealed partial class BudgetGuardService(BudgetGuard guard, TimeProvider time, ILogger<BudgetGuardService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(GuardState.RefreshEverySeconds);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(stoppingToken);
            await Task.Delay(Interval, time, stoppingToken);
        }
    }

    /// <summary>One round; never throws except on shutdown.</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await guard.RefreshAllAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Budget guard round failed; retrying in 30 seconds")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
