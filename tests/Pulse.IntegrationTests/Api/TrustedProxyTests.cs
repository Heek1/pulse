extern alias api;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Data;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Per-address limits count against the client behind a listed proxy, and against the
/// connection itself otherwise (decision 0038). Measured with the authentication-failure
/// budget, which ingest keeps per address.
/// </summary>
public sealed class TrustedProxyTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private static readonly IPAddress Proxy = IPAddress.Parse("10.0.0.1");
    private static readonly string WrongKey = "pk_bbbbbbbbbb_" + new string('b', 52);

    private TestDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync(infrastructure);

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.0.0.0/24, 192.0.2.10")]
    public async Task AListedProxy_PassesOnTheClientsAddress(string trusted)
    {
        await using var app = await StartAsync(trusted);

        await UseUpTheBudgetAsync(app, "203.0.113.7");

        // Another client behind the same proxy has a budget of its own.
        (await SendWrongKeyAsync(app, "203.0.113.8")).ShouldBe(HttpStatusCode.Unauthorized);

        // Addresses a client writes itself come before the one the proxy adds, and are never reached.
        (await SendWrongKeyAsync(app, "198.51.100.1, 203.0.113.7")).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("10.0.0.2")]
    [InlineData("192.168.0.0/16")]
    public async Task ForwardedHeaders_FromAnyoneElse_AreIgnored(string? trusted)
    {
        await using var app = await StartAsync(trusted);

        await UseUpTheBudgetAsync(app, "203.0.113.7");

        // Same connection, so the same budget, whatever the header says.
        (await SendWrongKeyAsync(app, "203.0.113.8")).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("10.0.0.0/99")]
    [InlineData("proxy.internal")]
    public void AListThatDoesNotParse_StopsTheApiFromStarting(string trusted)
    {
        using var app = CreateApp(trusted);

        var error = Should.Throw<InvalidOperationException>(() => app.CreateClient());
        error.Message.ShouldContain("Pulse:ForwardedHeaders:TrustedProxies");
        error.Message.ShouldContain(trusted);
    }

    private static async Task UseUpTheBudgetAsync(PulseAppFactory<api::Program> app, string client)
    {
        (await SendWrongKeyAsync(app, client)).ShouldBe(HttpStatusCode.Unauthorized);
        (await SendWrongKeyAsync(app, client)).ShouldBe(HttpStatusCode.Unauthorized);
        (await SendWrongKeyAsync(app, client)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    private static async Task<HttpStatusCode> SendWrongKeyAsync(PulseAppFactory<api::Program> app, string forwardedFor)
    {
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/spans", UriKind.Relative))
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WrongKey);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private async Task<PulseAppFactory<api::Program>> StartAsync(string? trustedProxies)
    {
        var app = CreateApp(trustedProxies);
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);
        return app;
    }

    private PulseAppFactory<api::Program> CreateApp(string? trustedProxies) => new(
        new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
            ["Pulse:Ingest:AuthFailuresPerMinute"] = "2",
            ["Pulse:ForwardedHeaders:TrustedProxies"] = trustedProxies,
        },
        services => services.AddSingleton<IStartupFilter>(new ConnectionFrom(Proxy)));

    /// <summary>The test server has no socket; every request arrives from the given address, as from a proxy.</summary>
    private sealed class ConnectionFrom(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = address;
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
