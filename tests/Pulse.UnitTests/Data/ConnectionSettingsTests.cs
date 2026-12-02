using Npgsql;
using Pulse.Data;

namespace Pulse.UnitTests.Data;

public sealed class ConnectionSettingsTests
{
    [Fact]
    public void ForPostgres_TagsConnectionsWithTheServiceName()
    {
        var result = ConnectionSettings.ForPostgres("Host=db;Database=pulse;Username=pulse", "pulse-api");

        new NpgsqlConnectionStringBuilder(result).ApplicationName.ShouldBe("pulse-api");
    }

    [Fact]
    public void ForPostgres_KeepsAnExplicitApplicationName()
    {
        var result = ConnectionSettings.ForPostgres("Host=db;Application Name=custom", "pulse-api");

        new NpgsqlConnectionStringBuilder(result).ApplicationName.ShouldBe("custom");
    }

    [Fact]
    public void ForPostgres_PreservesTheRestOfTheConnectionString()
    {
        var result = new NpgsqlConnectionStringBuilder(
            ConnectionSettings.ForPostgres("Host=db;Port=6543;Database=pulse;Username=u;Password=p", "pulse-api"));

        result.Host.ShouldBe("db");
        result.Port.ShouldBe(6543);
        result.Database.ShouldBe("pulse");
        result.Username.ShouldBe("u");
        result.Password.ShouldBe("p");
    }

    [Fact]
    public void ForPostgres_DisablesGssEncryptionUnlessConfigured()
    {
        new NpgsqlConnectionStringBuilder(ConnectionSettings.ForPostgres("Host=db", "pulse-api"))
            .GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
        new NpgsqlConnectionStringBuilder(ConnectionSettings.ForPostgres("Host=db;Gss Encryption Mode=Require", "pulse-api"))
            .GssEncryptionMode.ShouldBe(GssEncryptionMode.Require);
    }

    [Fact]
    public void ForRedis_StartsEvenWhenRedisIsDown()
    {
        var options = ConnectionSettings.ForRedis("cache:6379,abortConnect=true", "pulse-worker");

        options.AbortOnConnectFail.ShouldBeFalse();
    }

    [Fact]
    public void ForRedis_NamesTheClientUnlessConfigured()
    {
        ConnectionSettings.ForRedis("cache:6379", "pulse-worker").ClientName.ShouldBe("pulse-worker");
        ConnectionSettings.ForRedis("cache:6379,name=custom", "pulse-worker").ClientName.ShouldBe("custom");
    }
}
