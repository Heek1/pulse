using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Pulse.Core.Retention;
using Pulse.Data;
using Pulse.Data.Entities;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>
/// A migrated throw-away database plus Pulse's data services, with a clock the
/// test controls.
/// </summary>
public sealed class DataTestHost : IAsyncDisposable
{
    private DataTestHost(TestDatabase database, ServiceProvider services, FakeTimeProvider time)
    {
        Database = database;
        Services = services;
        Time = time;
    }

    public static DateTimeOffset DefaultNow { get; } = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    public TestDatabase Database { get; }

    public ServiceProvider Services { get; }

    public FakeTimeProvider Time { get; }

    /// <param name="infrastructure">The shared containers.</param>
    /// <param name="cancellationToken">Cancels the migration.</param>
    /// <param name="configure">Adds further services, such as <c>AddPulseAlerts</c>.</param>
    /// <param name="settings">Extra configuration values.</param>
    public static async Task<DataTestHost> CreateAsync(
        InfrastructureFixture infrastructure,
        CancellationToken cancellationToken,
        Action<IServiceCollection>? configure = null,
        IReadOnlyDictionary<string, string?>? settings = null)
    {
        ArgumentNullException.ThrowIfNull(infrastructure);
        var database = await TestDatabase.CreateAsync(infrastructure);
        var time = new FakeTimeProvider(DefaultNow);
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var collection = new ServiceCollection()
            .AddLogging()
            .AddMetrics()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<TimeProvider>(time)
            .AddPulseData("pulse-test");
        configure?.Invoke(collection);
        var services = collection.BuildServiceProvider();

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(cancellationToken);
        }

        return new DataTestHost(database, services, time);
    }

    /// <summary>Creates an organisation with one project; returns the project id.</summary>
    public async Task<Guid> CreateProjectAsync(short retentionDays = RetentionPolicy.DefaultDays, CancellationToken cancellationToken = default)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var organization = new Organization { Id = Guid.CreateVersion7(), Name = "Acme" };
        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            OrganizationId = organization.Id,
            Name = "Support bot",
            Slug = $"support-{Guid.NewGuid():N}"[..20],
            RetentionDays = retentionDays,
        };
        db.Organizations.Add(organization);
        db.Projects.Add(project);
        await db.SaveChangesAsync(cancellationToken);
        return project.Id;
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        await Database.DisposeAsync();
    }
}
