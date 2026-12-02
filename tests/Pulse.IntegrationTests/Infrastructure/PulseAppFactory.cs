using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>Hosts a Pulse service in memory with the given configuration.</summary>
/// <typeparam name="TEntryPoint">A type from the service assembly (its <c>Program</c>).</typeparam>
/// <param name="settings">Configuration values, applied before the service registers anything.</param>
/// <param name="configureServices">Replacements applied after the service's own registrations (fake clock, fake GitHub).</param>
public sealed class PulseAppFactory<TEntryPoint>(
    IReadOnlyDictionary<string, string?> settings,
    Action<IServiceCollection>? configureServices = null)
    : WebApplicationFactory<TEntryPoint>
    where TEntryPoint : class
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        foreach (var (key, value) in settings)
        {
            builder.UseSetting(key, value);
        }

        if (configureServices is not null)
        {
            builder.ConfigureTestServices(configureServices);
        }
    }
}

/// <summary>Connection settings for the shared containers, or for endpoints that refuse connections.</summary>
public static class Settings
{
    /// <summary>A closed loopback port: connections are refused immediately.</summary>
    public const string UnreachablePostgres = "Host=127.0.0.1;Port=1;Database=pulse;Username=pulse;Timeout=2";

    /// <summary>A closed loopback port: connections are refused immediately.</summary>
    public const string UnreachableRedis = "127.0.0.1:1,connectTimeout=1000";

    public static Dictionary<string, string?> For(string? postgres, string? redis) => new()
    {
        ["ConnectionStrings:Postgres"] = postgres,
        ["ConnectionStrings:Redis"] = redis,
    };
}
