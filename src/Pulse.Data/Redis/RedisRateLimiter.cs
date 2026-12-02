using System.Globalization;
using StackExchange.Redis;

namespace Pulse.Data.Redis;

/// <summary>
/// Token-bucket rate limiting in Redis, shared by every API instance. Several
/// buckets (for example per key and per IP) are checked atomically in one round
/// trip: a request is admitted only if every bucket has a token, and then takes
/// one from each. Time comes from the Redis server, so instances with skewed
/// clocks agree.
/// </summary>
public sealed class RedisRateLimiter(IConnectionMultiplexer redis, RedisKeys keys)
{
    // KEYS: bucket keys. ARGV: cost, then (capacity, refill per second) per key.
    // Returns 0 when admitted, otherwise the milliseconds until a token is available.
    private const string Script = """
        local cost = tonumber(ARGV[1])
        local time = redis.call('TIME')
        local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
        local tokens = {}
        local wait = 0
        for i = 1, #KEYS do
          local capacity = tonumber(ARGV[i * 2])
          local rate = tonumber(ARGV[i * 2 + 1])
          local state = redis.call('HMGET', KEYS[i], 't', 'ts')
          local t = tonumber(state[1])
          local ts = tonumber(state[2])
          if t == nil or ts == nil then
            t = capacity
            ts = now
          end
          t = math.min(capacity, t + math.max(0, now - ts) * rate / 1000)
          tokens[i] = t
          if t < 1 then
            local w = math.ceil((1 - t) * 1000 / rate)
            if w > wait then wait = w end
          end
        end
        for i = 1, #KEYS do
          local capacity = tonumber(ARGV[i * 2])
          local rate = tonumber(ARGV[i * 2 + 1])
          local t = tokens[i]
          if wait == 0 then t = t - cost end
          redis.call('HSET', KEYS[i], 't', tostring(t), 'ts', tostring(now))
          redis.call('PEXPIRE', KEYS[i], math.ceil(capacity * 1000 / rate) + 1000)
        end
        return wait
        """;

    /// <summary>
    /// Takes one token from every bucket if all have one. Returns <c>null</c> when
    /// admitted, otherwise how long to wait (for a <c>Retry-After</c> header).
    /// </summary>
    public Task<TimeSpan?> TryAcquireAsync(IReadOnlyList<RateLimitBucket> buckets) => EvaluateAsync(buckets, cost: 1);

    /// <summary>Like <see cref="TryAcquireAsync"/>, but only checks; takes no token.</summary>
    public Task<TimeSpan?> CheckAsync(IReadOnlyList<RateLimitBucket> buckets) => EvaluateAsync(buckets, cost: 0);

    private async Task<TimeSpan?> EvaluateAsync(IReadOnlyList<RateLimitBucket> buckets, int cost)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        ArgumentOutOfRangeException.ThrowIfZero(buckets.Count);

        var redisKeys = new RedisKey[buckets.Count];
        var values = new RedisValue[1 + (buckets.Count * 2)];
        values[0] = cost;
        for (var i = 0; i < buckets.Count; i++)
        {
            var bucket = buckets[i];
            redisKeys[i] = keys.RateLimit(bucket.Name);
            values[1 + (i * 2)] = bucket.Capacity.ToString(CultureInfo.InvariantCulture);
            values[2 + (i * 2)] = bucket.TokensPerSecond.ToString("R", CultureInfo.InvariantCulture);
        }

        var result = await redis.GetDatabase().ScriptEvaluateAsync(Script, redisKeys, values);
        var waitMs = (long)result;
        return waitMs <= 0 ? null : TimeSpan.FromMilliseconds(waitMs);
    }
}

/// <summary>One token bucket.</summary>
/// <param name="Name">Bucket identity, e.g. <c>key:&lt;id&gt;</c> or <c>ip:&lt;address&gt;</c>.</param>
/// <param name="Capacity">Burst size (whole tokens).</param>
/// <param name="TokensPerSecond">Sustained rate.</param>
public sealed record RateLimitBucket(string Name, int Capacity, double TokensPerSecond)
{
    public string Name { get; } = !string.IsNullOrWhiteSpace(Name) ? Name : throw new ArgumentException("A bucket needs a name.", nameof(Name));

    public int Capacity { get; } = Capacity >= 1 ? Capacity : throw new ArgumentOutOfRangeException(nameof(Capacity));

    public double TokensPerSecond { get; } = TokensPerSecond > 0 ? TokensPerSecond : throw new ArgumentOutOfRangeException(nameof(TokensPerSecond));
}
