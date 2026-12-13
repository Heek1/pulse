using Pulse.Data.Evals;

namespace Pulse.Worker;

/// <summary>
/// Grades the calls queued for judges (docs/decisions/0044): a full round is
/// followed at once by the next, otherwise the loop waits <see cref="Interval"/>.
/// </summary>
internal sealed partial class JudgeGradingService(JudgeGrader grader, TimeProvider time, ILogger<JudgeGradingService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var claimed = await RunOnceAsync(stoppingToken);
            if (claimed < JudgeGrader.BatchSize)
            {
                await Task.Delay(Interval, time, stoppingToken);
            }
        }
    }

    /// <summary>One round; returns how many calls were claimed, or 0 when the round failed.</summary>
    internal async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await grader.RunAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Judge grading round failed; retrying in 5 seconds")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
