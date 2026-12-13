using System.ComponentModel.DataAnnotations;

namespace Pulse.Data.Replay;

/// <summary><c>Pulse:Replay</c>: how often, and for how long, Replay may call a provider (docs/decisions/0035).</summary>
public sealed class ReplayOptions
{
    public const string Section = "Pulse:Replay";

    /// <summary>Replays each project may run a minute: every one is spent on the project's own key.</summary>
    [Range(1, 1_000)]
    public int RunsPerMinute { get; set; } = 10;

    /// <summary>Replays all projects together may run a minute.</summary>
    [Range(1, 100_000)]
    public int InstanceRunsPerMinute { get; set; } = 60;

    /// <summary>How long one replay may take, from connecting to the last byte of the answer.</summary>
    [Range(5, 300)]
    public int TimeoutSeconds { get; set; } = 60;
}
