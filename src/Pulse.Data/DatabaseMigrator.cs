using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pulse.Data.Partitions;
using Pulse.Data.Seed;

namespace Pulse.Data;

/// <summary>
/// Brings a database to the current schema: applies EF Core migrations (which
/// take a database lock, so concurrent runs are safe), creates the partitions
/// the services need right away, and loads the bundled model prices.
/// Idempotent: running it again changes nothing.
/// </summary>
public sealed partial class DatabaseMigrator(
    PulseDbContext db,
    PartitionManager partitions,
    ModelPriceSeeder prices,
    ILogger<DatabaseMigrator> logger)
{
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        LogApplying(logger, pending.Count);
        await db.Database.MigrateAsync(cancellationToken);

        var changes = await partitions.MaintainAsync(cancellationToken);
        if (changes.WasSkipped)
        {
            // Another instance holds the maintenance lock and will create them.
            LogPartitionsDeferred(logger);
        }

        await prices.SeedAsync(cancellationToken);
        LogDone(logger);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applying {Count} pending migration(s)")]
    private static partial void LogApplying(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Partition maintenance is running elsewhere; skipping it here")]
    private static partial void LogPartitionsDeferred(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Database is up to date")]
    private static partial void LogDone(ILogger logger);
}
