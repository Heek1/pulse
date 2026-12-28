using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Pulse.Core.Diagnostics;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Budgets;
using Pulse.Data.Evals;
using Pulse.Data.Feedback;
using Pulse.Data.Health;
using Pulse.Data.Ingest;
using Pulse.Data.Live;
using Pulse.Data.Partitions;
using Pulse.Data.Query;
using Pulse.Data.Redis;
using Pulse.Data.Seed;
using Pulse.Data.Sessions;
using Pulse.Data.Tenancy;
using StackExchange.Redis;

namespace Pulse.Data;

/// <summary>Registers PostgreSQL and Redis clients and their readiness checks.</summary>
public static class DataServiceCollectionExtensions
{
    /// <summary>Upper bound for one readiness check, so a hung dependency cannot hang the probe.</summary>
    internal static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Adds a pooled <see cref="NpgsqlDataSource"/>, a shared
    /// <see cref="IConnectionMultiplexer"/>, and readiness checks for both.
    /// Connection strings are read from configuration when first needed and
    /// validated when the host starts, so a missing value fails fast with a clear message.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clientName">Service name reported to PostgreSQL and Redis, e.g. <c>pulse-api</c>.</param>
    public static IServiceCollection AddPulseData(this IServiceCollection services, string clientName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);

        services.AddOptions<DataOptions>()
            .Configure<IConfiguration>(static (options, configuration) =>
            {
                options.PostgresConnectionString = configuration.GetConnectionString(DataOptions.PostgresName) ?? string.Empty;
                options.RedisConnectionString = configuration.GetConnectionString(DataOptions.RedisName) ?? string.Empty;
                options.RedisKeyPrefix = configuration["Pulse:Redis:KeyPrefix"] ?? options.RedisKeyPrefix;
            })
            .Validate(
                static options => options.RedisKeyPrefix.Length is > 0 and <= 64 && !options.RedisKeyPrefix.Any(char.IsWhiteSpace),
                "Pulse:Redis:KeyPrefix must be 1-64 characters without whitespace.")
            .Validate(
                static options => !string.IsNullOrWhiteSpace(options.PostgresConnectionString),
                "Connection string 'Postgres' is missing. Set ConnectionStrings__Postgres.")
            .Validate(
                static options => !string.IsNullOrWhiteSpace(options.RedisConnectionString),
                "Connection string 'Redis' is missing. Set ConnectionStrings__Redis.")
            .ValidateOnStart();

        services.AddSingleton(serviceProvider =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<DataOptions>>().Value;
            var builder = new NpgsqlDataSourceBuilder(ConnectionSettings.ForPostgres(options.PostgresConnectionString, clientName));
            builder.UseLoggerFactory(serviceProvider.GetRequiredService<ILoggerFactory>());
            return builder.Build();
        });

        services.AddSingleton<IConnectionMultiplexer>(serviceProvider =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<DataOptions>>().Value;
            var configuration = ConnectionSettings.ForRedis(options.RedisConnectionString, clientName);
            configuration.LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
            return ConnectionMultiplexer.Connect(configuration);
        });

        services.AddDbContext<PulseDbContext>((serviceProvider, options) =>
            PulseDbContextOptions.Configure(options, serviceProvider.GetRequiredService<NpgsqlDataSource>()));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PartitionManager>();
        services.TryAddSingleton<ModelPriceSeeder>();
        services.TryAddScoped<DatabaseMigrator>();

        services.TryAddSingleton(serviceProvider => new RedisKeys(serviceProvider.GetRequiredService<IOptions<DataOptions>>().Value.RedisKeyPrefix));
        services.TryAddSingleton<RedisRateLimiter>();
        services.TryAddSingleton<SpanStreamProducer>();
        services.TryAddSingleton<PriceCatalog>();
        services.TryAddSingleton<EvaluatorCatalog>();
        services.TryAddSingleton<EvalStore>();
        services.TryAddSingleton<TraceDayAssigner>();
        services.TryAddSingleton<SpanBatchWriter>();
        services.TryAddSingleton<ISpanBatchWriter>(serviceProvider => serviceProvider.GetRequiredService<SpanBatchWriter>());
        services.TryAddSingleton<LivePublisher>();
        services.TryAddSingleton<TraceReader>();
        services.TryAddSingleton<TraceExporter>();
        services.TryAddSingleton<SessionReader>();
        services.TryAddSingleton<UserReader>();
        services.TryAddSingleton<ErrorReader>();
        services.TryAddSingleton<ModelMetricsReader>();
        services.TryAddSingleton<PrivacyMetricsReader>();
        services.TryAddSingleton<PromptMetricsReader>();
        services.TryAddSingleton<FeedbackMetricsReader>();
        services.TryAddSingleton<ModelSwapReader>();
        services.TryAddSingleton<BudgetEvaluator>();
        services.TryAddSingleton<GuardStateCache>();
        services.TryAddSingleton<BudgetGuard>();

        services.TryAddSingleton<ApiKeyHasher>();
        services.TryAddSingleton<ApiKeyAuthenticator>();
        services.TryAddSingleton<KeyRevocations>();
        services.TryAddScoped<ApiKeyIssuer>();

        services.TryAddScoped<SessionStore>();
        services.TryAddScoped<UserProvisioner>();
        services.TryAddScoped<MembershipEditor>();
        services.TryAddSingleton<ProjectPurger>();
        services.TryAddSingleton<DeadLetterStore>();
        services.TryAddSingleton<FeedbackStore>();
        services.TryAddScoped<AuditLog>();

        services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("postgres", HealthStatus.Unhealthy, [HealthTags.Ready], HealthCheckTimeout)
            .AddCheck<RedisHealthCheck>("redis", HealthStatus.Unhealthy, [HealthTags.Ready], HealthCheckTimeout);

        return services;
    }
}
