using StackExchange.Redis;

namespace Pulse.Data.Redis;

/// <summary>
/// Appends accepted batches to the ingest stream. The length check and the append
/// are one atomic script: when workers fall behind, the API answers
/// <c>429</c> and the SDK retries later — nothing is dropped or trimmed silently.
/// </summary>
public sealed class SpanStreamProducer(IConnectionMultiplexer redis, RedisKeys keys)
{
    /// <summary>Format version of stream entries.</summary>
    public const string EntryVersion = "1";

    // Workers trim entries they have acknowledged, so XLEN is the backlog.
    private const string Script = """
        if redis.call('XLEN', KEYS[1]) >= tonumber(ARGV[1]) then
          return false
        end
        return redis.call('XADD', KEYS[1], '*', 'v', ARGV[2], 'project', ARGV[3], 'body', ARGV[4])
        """;

    /// <summary>
    /// Appends one envelope unless the stream already holds <paramref name="maxBacklog"/>
    /// entries. Returns the entry id, or <c>null</c> under backpressure.
    /// </summary>
    public async Task<string?> TryAppendAsync(Guid projectId, ReadOnlyMemory<byte> envelope, long maxBacklog)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBacklog);

        var result = await redis.GetDatabase().ScriptEvaluateAsync(
            Script,
            [keys.SpanStream],
            [maxBacklog, EntryVersion, projectId.ToString("N"), envelope]);

        return result.IsNull ? null : (string?)result;
    }
}
