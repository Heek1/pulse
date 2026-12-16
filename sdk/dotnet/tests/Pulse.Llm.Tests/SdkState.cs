namespace Pulse.Llm.Tests;

/// <summary>Tests that change the SDK's global state (the active client, the logger) run one at a time.</summary>
[CollectionDefinition(nameof(SdkState), DisableParallelization = true)]
public sealed class SdkState;

/// <summary>Collects the SDK's warnings.</summary>
internal sealed class ListLogger : IPulseLogger
{
    private readonly Lock _sync = new();
    private readonly List<string> _warnings = [];

    public IReadOnlyList<string> Warnings
    {
        get
        {
            lock (_sync)
            {
                return [.. _warnings];
            }
        }
    }

    public void Warn(string message)
    {
        lock (_sync)
        {
            _warnings.Add(message);
        }
    }
}

/// <summary>Waits for something a background task does.</summary>
internal static class Eventually
{
    public static async Task Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the condition did not come true in time");
            }

            await Task.Delay(10);
        }
    }
}
