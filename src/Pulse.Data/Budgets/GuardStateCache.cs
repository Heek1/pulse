using System.Text.Json;
using Pulse.Core.Budgets;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Data.Budgets;

/// <summary>
/// Guard states in Redis, so <c>GET /v1/guard</c> never reads PostgreSQL
/// (decisions 0010 and 0026). An entry outlives a few missed evaluations and then
/// expires, and a missing entry reads as an inactive guard: the app carries on.
/// </summary>
public sealed class GuardStateCache(IConnectionMultiplexer redis, RedisKeys keys)
{
    /// <summary>Four evaluation rounds: one slow round does not switch the guard off.</summary>
    public static readonly TimeSpan TimeToLive = TimeSpan.FromSeconds(GuardState.RefreshEverySeconds * 4);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task WriteAsync(Guid projectId, GuardState state) =>
        redis.GetDatabase().StringSetAsync(keys.Guard(projectId), JsonSerializer.Serialize(state, Json), TimeToLive);

    public Task RemoveAsync(Guid projectId) => redis.GetDatabase().KeyDeleteAsync(keys.Guard(projectId));

    /// <summary>The project's guard state, or <see cref="GuardState.Inactive"/> when there is none.</summary>
    public async Task<GuardState> ReadAsync(Guid projectId)
    {
        var value = await redis.GetDatabase().StringGetAsync(keys.Guard(projectId));
        if (value.IsNullOrEmpty)
        {
            return GuardState.Inactive;
        }

        try
        {
            return JsonSerializer.Deserialize<GuardState>(value.ToString(), Json) ?? GuardState.Inactive;
        }
        catch (JsonException)
        {
            return GuardState.Inactive; // written by another version; the next evaluation replaces it
        }
    }
}
