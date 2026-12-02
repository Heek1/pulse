namespace Pulse.Data;

/// <summary>
/// Connection settings for Pulse's data stores, bound from the standard
/// <c>ConnectionStrings</c> section (environment: <c>ConnectionStrings__Postgres</c>,
/// <c>ConnectionStrings__Redis</c>).
/// </summary>
public sealed class DataOptions
{
    /// <summary>Name of the PostgreSQL entry in <c>ConnectionStrings</c>.</summary>
    public const string PostgresName = "Postgres";

    /// <summary>Name of the Redis entry in <c>ConnectionStrings</c>.</summary>
    public const string RedisName = "Redis";

    /// <summary>Npgsql connection string.</summary>
    public string PostgresConnectionString { get; set; } = string.Empty;

    /// <summary>StackExchange.Redis configuration string.</summary>
    public string RedisConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Prefix of every Redis key Pulse uses (<c>Pulse:Redis:KeyPrefix</c>), so several
    /// installations or test runs can share one Redis without colliding.
    /// </summary>
    public string RedisKeyPrefix { get; set; } = "pulse:";
}
