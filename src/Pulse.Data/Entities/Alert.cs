namespace Pulse.Data.Entities;

/// <summary>
/// A threshold on one of a project's metrics, and the webhook that hears when
/// it is crossed (docs/decisions/0028).
/// </summary>
public sealed class AlertRule
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Name { get; set; }

    /// <summary><c>error_rate</c>, <c>cost</c>, <c>p95_latency</c> or <c>calls</c>.</summary>
    public required string Metric { get; set; }

    /// <summary><c>above</c> or <c>below</c>.</summary>
    public required string Comparison { get; set; }

    public double Threshold { get; set; }

    public int WindowMinutes { get; set; }

    public required string WebhookUrl { get; set; }

    /// <summary>The signing secret, encrypted with Data Protection; never sent back to a client.</summary>
    public required string SecretProtected { get; set; }

    public bool Enabled { get; set; }

    /// <summary><c>ok</c> or <c>firing</c>.</summary>
    public required string State { get; set; }

    public DateTimeOffset StateSince { get; set; }

    /// <summary>What the last evaluation saw; null when the window had too little data.</summary>
    public double? LastValue { get; set; }

    public DateTimeOffset? EvaluatedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One stretch of time a rule was firing.</summary>
public sealed class AlertEvent
{
    public Guid Id { get; set; }

    public Guid RuleId { get; set; }

    public Guid ProjectId { get; set; }

    public DateTimeOffset FiredAt { get; set; }

    public double FiredValue { get; set; }

    public DateTimeOffset? ResolvedAt { get; set; }

    public double? ResolvedValue { get; set; }
}

/// <summary>
/// A webhook to send, or one that was sent: the outbox the workers drain. The
/// body is written once; each attempt signs it afresh.
/// </summary>
public sealed class AlertDelivery
{
    public Guid Id { get; set; }

    public Guid RuleId { get; set; }

    public Guid ProjectId { get; set; }

    public Guid? EventId { get; set; }

    /// <summary><c>firing</c>, <c>resolved</c> or <c>test</c>.</summary>
    public required string Kind { get; set; }

    public required string Body { get; set; }

    /// <summary><c>pending</c>, <c>delivered</c> or <c>failed</c>.</summary>
    public required string Status { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the next attempt is due; null once delivered or given up.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>The receiver's HTTP status on the last attempt, if it answered.</summary>
    public int? LastStatusCode { get; set; }

    /// <summary>Why the last attempt failed, as one of a fixed set of reasons; never the receiver's own words.</summary>
    public string? LastError { get; set; }
}
