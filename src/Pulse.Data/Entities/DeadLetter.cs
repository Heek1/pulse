namespace Pulse.Data.Entities;

/// <summary>
/// A stream entry the workers accepted but could not store (docs/decisions/0041),
/// kept with the error so a project's owners can see it and retry it.
/// </summary>
public sealed class DeadLetter
{
    /// <summary>Version 7, from when it failed: newest first is <c>id</c> descending.</summary>
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    /// <summary>The ingest stream entry id; unique, so moving an entry twice stores it once.</summary>
    public required string EntryId { get; set; }

    /// <summary>Why it failed, at most 1,000 characters; never a stack trace.</summary>
    public required string Error { get; set; }

    /// <summary>Data failures counted before it was moved; 0 when it could not be read at all.</summary>
    public int Failures { get; set; }

    /// <summary>The stream entry's body, exactly as the API wrote it. Never sent to a browser.</summary>
    public required byte[] Body { get; set; }

    /// <summary>When the API accepted it; null when the body cannot be read.</summary>
    public DateTimeOffset? ReceivedAt { get; set; }

    public int Spans { get; set; }

    public int Traces { get; set; }

    /// <summary>Up to five distinct span names, in order.</summary>
    public string[] SpanNames { get; set; } = [];

    public DateTimeOffset FailedAt { get; set; }

    /// <summary>When the maintenance pass deletes it.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Dead letters of a project that arrived after its cap was reached: counted, not kept (docs/decisions/0041).</summary>
public sealed class DeadLetterOverflow
{
    public Guid ProjectId { get; set; }

    public long Count { get; set; }

    public DateTimeOffset FirstAt { get; set; }

    public DateTimeOffset LastAt { get; set; }
}
