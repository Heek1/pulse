using System.Globalization;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Data.Ingest;

/// <summary>
/// Gives every trace one storage day and retention class, the first time any of
/// its spans is processed, and returns the same answer for every later span —
/// atomically across workers. A trace and all its spans therefore land in one
/// partition (decision 0008), even when the root span arrives last or a day later.
/// </summary>
public sealed class TraceDayAssigner(IConnectionMultiplexer redis, RedisKeys keys)
{
    /// <summary>How long an assignment is remembered; spans of a trace arriving later start a new row.</summary>
    public static readonly TimeSpan AssignmentLifetime = TimeSpan.FromDays(2);

    // KEYS: one per trace. ARGV[1]: lifetime in seconds; ARGV[i + 1]: proposed value for KEYS[i].
    private const string Script = """
        local result = {}
        for i = 1, #KEYS do
          local value = redis.call('GET', KEYS[i])
          if not value then
            value = ARGV[i + 1]
            redis.call('SET', KEYS[i], value, 'EX', ARGV[1])
          end
          result[i] = value
        end
        return result
        """;

    /// <summary>The trace's assignment if it is still remembered, without making one.</summary>
    public async Task<TraceAssignment?> FindAsync(Guid projectId, Guid traceId)
    {
        var value = await redis.GetDatabase().StringGetAsync(keys.TraceAssignment(projectId, traceId));
        return value.IsNull ? null : TraceAssignment.Parse(value.ToString());
    }

    /// <summary>Returns the assignment of each trace, proposing <c>Proposed</c> for traces seen for the first time.</summary>
    public async Task<Dictionary<(Guid ProjectId, Guid TraceId), TraceAssignment>> AssignAsync(
        IReadOnlyList<(Guid ProjectId, Guid TraceId, TraceAssignment Proposed)> traces)
    {
        ArgumentNullException.ThrowIfNull(traces);
        var assignments = new Dictionary<(Guid, Guid), TraceAssignment>(traces.Count);
        if (traces.Count == 0)
        {
            return assignments;
        }

        var redisKeys = new RedisKey[traces.Count];
        var values = new RedisValue[traces.Count + 1];
        values[0] = (long)AssignmentLifetime.TotalSeconds;
        for (var i = 0; i < traces.Count; i++)
        {
            redisKeys[i] = keys.TraceAssignment(traces[i].ProjectId, traces[i].TraceId);
            values[i + 1] = traces[i].Proposed.ToString();
        }

        var result = (RedisResult[])(await redis.GetDatabase().ScriptEvaluateAsync(Script, redisKeys, values))!;
        for (var i = 0; i < traces.Count; i++)
        {
            assignments[(traces[i].ProjectId, traces[i].TraceId)] = TraceAssignment.Parse((string)result[i]!);
        }

        return assignments;
    }
}

/// <summary>Where a trace is stored: its partition day and retention class.</summary>
public readonly record struct TraceAssignment(DateOnly Day, short RetentionDays)
{
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Day:yyyyMMdd}:{RetentionDays}");

    public static TraceAssignment Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var parts = value.Split(':');
        if (parts.Length != 2
            || !DateOnly.TryParseExact(parts[0], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || !short.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var retention))
        {
            throw new FormatException($"Invalid trace assignment '{value}'.");
        }

        return new TraceAssignment(day, retention);
    }
}
