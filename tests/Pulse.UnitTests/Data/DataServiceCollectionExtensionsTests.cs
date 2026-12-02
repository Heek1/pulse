using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Pulse.Core.Diagnostics;
using Pulse.Data;

namespace Pulse.UnitTests.Data;

public sealed class DataServiceCollectionExtensionsTests
{
    private const string Postgres = "Host=db;Database=pulse;Username=pulse";
    private const string Redis = "cache:6379";

    [Fact]
    public void Options_AreReadFromConnectionStrings()
    {
        using var provider = Build(("ConnectionStrings:Postgres", Postgres), ("ConnectionStrings:Redis", Redis));

        var options = provider.GetRequiredService<IOptions<DataOptions>>().Value;

        options.PostgresConnectionString.ShouldBe(Postgres);
        options.RedisConnectionString.ShouldBe(Redis);
    }

    [Theory]
    [InlineData(null, Redis, "ConnectionStrings__Postgres")]
    [InlineData(Postgres, null, "ConnectionStrings__Redis")]
    [InlineData("  ", Redis, "ConnectionStrings__Postgres")]
    public void Options_FailWithAnActionableMessage_WhenAConnectionStringIsMissing(string? postgres, string? redis, string expectedHint)
    {
        using var provider = Build(("ConnectionStrings:Postgres", postgres), ("ConnectionStrings:Redis", redis));

        var exception = Should.Throw<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DataOptions>>().Value);

        exception.Message.ShouldContain(expectedHint);
    }

    [Fact]
    public void ReadinessChecks_AreRegisteredForPostgresAndRedis_WithATimeout()
    {
        using var provider = Build(("ConnectionStrings:Postgres", Postgres), ("ConnectionStrings:Redis", Redis));

        var registrations = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        registrations.Select(r => r.Name).ShouldBe(["postgres", "redis"], ignoreOrder: true);
        registrations.ShouldAllBe(r => r.Tags.Contains(HealthTags.Ready));
        registrations.ShouldAllBe(r => r.Timeout == DataServiceCollectionExtensions.HealthCheckTimeout);
        registrations.ShouldAllBe(r => r.FailureStatus == HealthStatus.Unhealthy);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void AddPulseData_RequiresAClientName(string? clientName) =>
        Should.Throw<ArgumentException>(() => new ServiceCollection().AddPulseData(clientName!));

    private static ServiceProvider Build(params (string Key, string? Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

        return new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddLogging()
            .AddPulseData("pulse-test")
            .BuildServiceProvider();
    }
}
