using StackExchange.Redis;

namespace Pulse.Data.Redis;

/// <summary>Every Redis key Pulse uses, under one configurable prefix.</summary>
/// <param name="prefix">For example <c>pulse:</c>.</param>
public sealed class RedisKeys(string prefix)
{
    /// <summary>The ingest stream: one entry per accepted request.</summary>
    public RedisKey SpanStream { get; } = prefix + "spans";

    /// <summary>
    /// Where versions before decision 0041 kept dead letters. The worker moves
    /// what it finds here to PostgreSQL on start and writes nothing new.
    /// </summary>
    public RedisKey DeadLetterStream { get; } = prefix + "spans:dead";

    /// <summary>Hash of stream entry id → number of non-transient processing failures.</summary>
    public RedisKey FailureCounts { get; } = prefix + "spans:failures";

    /// <summary>A token bucket for rate limiting.</summary>
    public RedisKey RateLimit(string bucket) => prefix + "rl:" + bucket;

    /// <summary>A project's Budget Guard state, as <c>GET /v1/guard</c> serves it (decision 0026).</summary>
    public RedisKey Guard(Guid projectId) => $"{prefix}guard:{projectId:N}";

    /// <summary>Pub/Sub channel on which workers announce stored traces to the API instances (decision 0027).</summary>
    public RedisChannel LiveChannel { get; } = RedisChannel.Literal(prefix + "live");

    /// <summary>Pub/Sub channel on which API instances announce revoked keys and deleted projects (decision 0037).</summary>
    public RedisChannel KeyRevocationChannel { get; } = RedisChannel.Literal(prefix + "keys:revoked");

    /// <summary>The storage day and retention assigned to a trace (decision 0008).</summary>
    public RedisKey TraceAssignment(Guid projectId, Guid traceId) => $"{prefix}trace:{projectId:N}:{traceId:N}";
}
