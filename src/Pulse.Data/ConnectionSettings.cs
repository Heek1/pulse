using Npgsql;
using StackExchange.Redis;

namespace Pulse.Data;

/// <summary>Turns configured connection strings into client settings with Pulse's defaults.</summary>
internal static class ConnectionSettings
{
    /// <summary>
    /// Tags PostgreSQL connections with the service name, so <c>pg_stat_activity</c>
    /// shows which Pulse process holds each connection. An explicit
    /// <c>Application Name</c> in the configuration wins.
    /// </summary>
    public static string ForPostgres(string connectionString, string clientName)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrEmpty(builder.ApplicationName))
        {
            builder.ApplicationName = clientName;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// The process must start even while Redis is down: readiness reports the
    /// outage and the client keeps reconnecting in the background.
    /// </summary>
    public static ConfigurationOptions ForRedis(string connectionString, string clientName)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ClientName ??= clientName;
        return options;
    }
}
