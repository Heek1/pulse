using Pulse.IntegrationTests.Infrastructure;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(InfrastructureFixture))]

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>
/// One PostgreSQL and one Redis container for the whole test assembly, started
/// in parallel. Images match <c>deploy/docker-compose.yml</c>.
/// </summary>
public sealed class InfrastructureFixture : IAsyncLifetime
{
    public const string PostgresImage = "postgres:17.12-alpine";
    public const string RedisImage = "redis:7.4.12-alpine";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(PostgresImage).Build();
    private readonly RedisContainer _redis = new RedisBuilder(RedisImage).Build();

    public string PostgresConnectionString => _postgres.GetConnectionString();

    public string RedisConnectionString => _redis.GetConnectionString();

    public async ValueTask InitializeAsync() =>
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await _postgres.DisposeAsync();
        await _redis.DisposeAsync();
    }
}
