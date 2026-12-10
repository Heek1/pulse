using System.ComponentModel.DataAnnotations;

namespace Pulse.Worker;

/// <summary>Stream consumer settings (<c>Pulse:Worker</c>).</summary>
public sealed class WorkerOptions
{
    public const string Section = "Pulse:Worker";

    /// <summary>Consumer group shared by all workers; each entry goes to one of them.</summary>
    [Required]
    [RegularExpression("^[a-z0-9-]{1,64}$")]
    public string ConsumerGroup { get; set; } = "pulse-workers";

    /// <summary>Stream entries (requests) read and stored per transaction.</summary>
    [Range(1, 500)]
    public int BatchSize { get; set; } = 50;

    /// <summary>Pause between polls when the stream is empty.</summary>
    [Range(10, 10_000)]
    public int IdleDelayMilliseconds { get; set; } = 250;

    /// <summary>Pause after a failed batch before trying again.</summary>
    [Range(100, 60_000)]
    public int ErrorDelayMilliseconds { get; set; } = 2_000;

    /// <summary>
    /// An entry read but not acknowledged for this long is taken over by another
    /// worker (its reader crashed, or its batch failed).
    /// </summary>
    [Range(100, 3_600_000)]
    public int ClaimIdleMilliseconds { get; set; } = 60_000;

    /// <summary>Non-transient failures of one entry before it becomes a dead letter of its project (decision 0041).</summary>
    [Range(1, 20)]
    public int MaxFailures { get; set; } = 3;
}
