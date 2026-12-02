using Npgsql;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>
/// A throw-away database on the shared PostgreSQL container, so tests that
/// migrate, partition or move the clock never see each other's state.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly string _adminConnectionString;

    private TestDatabase(string adminConnectionString, string name, string connectionString)
    {
        _adminConnectionString = adminConnectionString;
        Name = name;
        ConnectionString = connectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    public static async Task<TestDatabase> CreateAsync(InfrastructureFixture infrastructure)
    {
        ArgumentNullException.ThrowIfNull(infrastructure);
        var name = $"pulse_test_{Guid.NewGuid():N}";
        await ExecuteAsync(infrastructure.PostgresConnectionString, $"""CREATE DATABASE "{name}" """);

        var connectionString = new NpgsqlConnectionStringBuilder(infrastructure.PostgresConnectionString) { Database = name }.ConnectionString;
        return new TestDatabase(infrastructure.PostgresConnectionString, name, connectionString);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync(_adminConnectionString, $"""DROP DATABASE IF EXISTS "{Name}" WITH (FORCE)""");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
#pragma warning disable CA2100 // Database names are generated from a GUID.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }
}
