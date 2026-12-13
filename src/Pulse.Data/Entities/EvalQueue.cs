namespace Pulse.Data.Entities;

/// <summary>
/// A sampled model call waiting for its judge (docs/decisions/0044). The writer
/// adds it in the transaction that stores the call; a worker claims it with a
/// lease, grades it and removes it.
/// </summary>
public sealed class EvalQueueItem
{
    public Guid EvaluatorId { get; set; }

    public Guid ProjectId { get; set; }

    /// <summary>With <see cref="Day"/>, where the call is stored.</summary>
    public short RetentionDays { get; set; }

    public DateOnly Day { get; set; }

    public Guid TraceId { get; set; }

    public long SpanId { get; set; }

    public DateTimeOffset EnqueuedAt { get; set; }

    /// <summary>When it may be claimed: now, after a retry's wait, or once a lease runs out.</summary>
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>Claims so far; each claim is one try.</summary>
    public int Attempts { get; set; }
}

/// <summary>What one judge spent in one UTC day (docs/decisions/0044): never counted as spans or cost.</summary>
public sealed class EvaluatorUsage
{
    public Guid EvaluatorId { get; set; }

    public DateOnly Day { get; set; }

    /// <summary>Calls the provider answered; the daily limit counts these.</summary>
    public int Calls { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    /// <summary>At Pulse's prices; calls to a model it has no price for are counted in <see cref="Unpriced"/>.</summary>
    public decimal CostUsd { get; set; }

    public int Unpriced { get; set; }
}
