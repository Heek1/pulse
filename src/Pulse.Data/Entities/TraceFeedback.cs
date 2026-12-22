using Pulse.Core.Feedback;

namespace Pulse.Data.Entities;

/// <summary>
/// What a person thought of a trace's answer (docs/decisions/0051). At most one per
/// trace: sending another replaces it.
/// </summary>
public sealed class TraceFeedback
{
    public Guid ProjectId { get; set; }

    public Guid TraceId { get; set; }

    /// <summary>The retention class the trace is stored under.</summary>
    public short RetentionDays { get; set; }

    /// <summary>The storage day of the trace; the feedback is deleted when that day's traces are.</summary>
    public DateOnly Day { get; set; }

    public FeedbackRating Rating { get; set; }

    /// <summary>What the person wrote, at most 2,000 characters.</summary>
    public string? Comment { get; set; }

    /// <summary>When Pulse received it.</summary>
    public DateTimeOffset RatedAt { get; set; }
}
