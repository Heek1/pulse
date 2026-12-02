using StackExchange.Redis;

namespace Pulse.Data.Redis;

/// <summary>Every Redis key Pulse uses, under one configurable prefix.</summary>
/// <param name="prefix">For example <c>pulse:</c>.</param>
public sealed class RedisKeys(string prefix)
{
    /// <summary>The ingest stream: one entry per accepted request.</summary>
    public RedisKey SpanStream { get; } = prefix + "spans";

    /// <summary>Entries that failed processing repeatedly, with the error.</summary>
    public RedisKey DeadLetterStream { get; } = prefix + "spans:dead";

    /// <summary>Hash of stream entry id → number of non-transient processing failures.</summary>
    public RedisKey FailureCounts { get; } = prefix + "spans:failures";

    /// <summary>A token bucket for rate limiting.</summary>
    public RedisKey RateLimit(string bucket) => prefix + "rl:" + bucket;

    /// <summary>The storage day and retention assigned to a trace (decision 0008).</summary>
    public RedisKey TraceAssignment(Guid projectId, Guid traceId) => $"{prefix}trace:{projectId:N}:{traceId:N}";
}
