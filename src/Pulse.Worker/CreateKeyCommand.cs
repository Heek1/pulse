using Microsoft.Extensions.Logging.Console;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Tenancy;
using Pulse.Hosting;

namespace Pulse.Worker;

/// <summary>
/// Creates an ingest key for local development and demos:
/// <c>docker compose exec worker /app/pulse create-key [--project demo] [--name local]</c>.
/// The project (and a "Local" organisation) is created if needed. Only the key is
/// written to standard output, so scripts can capture it; it is shown this once.
/// Anyone who can run this already has database access, so it grants nothing new.
/// </summary>
internal static partial class CreateKeyCommand
{
    public const string Name = "create-key";

    public static bool IsRequested(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args is [Name, ..];
    }

    /// <summary>Returns the process exit code: 0 on success, 1 on failure, 64 on bad arguments.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (!TryParse(args, out var project, out var keyName))
        {
            await Console.Error.WriteLineAsync("Usage: create-key [--project <slug>] [--name <key name>]");
            return HealthProbe.UsageError;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.AddPulseLogging();

        // Standard output carries only the key, so scripts can capture it; logs go to standard error.
        builder.Services.Configure<ConsoleLoggerOptions>(static options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Services.AddPulseData(clientName: "pulse-cli");
        builder.Services.AddScoped<ProjectProvisioner>();

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Pulse.CreateKey");
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var projectId = await scope.ServiceProvider.GetRequiredService<ProjectProvisioner>().EnsureProjectAsync(project, CancellationToken.None);
            var issued = await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>()
                .IssueAsync(projectId, keyName, AuditActor.CommandLine, CancellationToken.None);
            await Console.Error.WriteLineAsync($"Created key {issued.Prefix} for project '{project}'. It will not be shown again.");
            await Console.Out.WriteLineAsync(issued.Key);
            return 0;
        }
        catch (Exception exception)
        {
            LogFailed(logger, exception);
            return 1;
        }
    }

    internal static bool TryParse(IReadOnlyList<string> args, out string project, out string keyName)
    {
        project = "demo";
        keyName = "local";
        for (var i = 1; i < args.Count; i += 2)
        {
            if (i + 1 >= args.Count)
            {
                return false;
            }

            switch (args[i])
            {
                case "--project": project = args[i + 1]; break;
                case "--name": keyName = args[i + 1]; break;
                default: return false;
            }
        }

        return ProjectProvisioner.IsValidSlug(project) && keyName.Length is > 0 and <= 100;
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Creating an API key failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
