using Pulse.Data;
using Pulse.Hosting;

namespace Pulse.Worker;

/// <summary>
/// One-shot schema migration: <c>/app/pulse migrate</c> in the container,
/// <c>dotnet run --project src/Pulse.Worker -- migrate</c> locally. Docker
/// Compose runs it before the API and the worker start.
/// </summary>
internal static partial class MigrateCommand
{
    public const string Name = "migrate";

    public static bool IsRequested(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args is [Name, ..];
    }

    /// <summary>Returns the process exit code: 0 on success, 1 on failure.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args[1..]);
        builder.AddPulseLogging();

        // On a fresh database EF Core probes for its history table and logs the
        // expected "relation does not exist" as an error. Real failures still
        // surface below as an exception with the critical log entry.
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);
        builder.Services.AddPulseData(clientName: "pulse-migrate");

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Pulse.Migrate");

        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(CancellationToken.None);
            return 0;
        }
        catch (Exception exception)
        {
            LogFailed(logger, exception);
            return 1;
        }
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Database migration failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
