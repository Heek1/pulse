extern alias api;
extern alias worker;

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests;

public sealed class HealthEndpointTests(InfrastructureFixture infrastructure)
{
    [Fact]
    public async Task Api_Readiness_IsHealthy_WhenPostgresAndRedisAnswer()
    {
        await using var app = Api(infrastructure.PostgresConnectionString, infrastructure.RedisConnectionString);

        var (status, body) = await GetAsync(app.CreateClient(), "/readyz");

        status.ShouldBe(HttpStatusCode.OK);
        body.GetProperty("status").GetString().ShouldBe("Healthy");
        CheckStatus(body, "postgres").ShouldBe("Healthy");
        CheckStatus(body, "redis").ShouldBe("Healthy");
    }

    [Fact]
    public async Task Worker_Readiness_IsHealthy_WhenPostgresAndRedisAnswer()
    {
        await using var app = new PulseAppFactory<worker::Program>(
            Settings.For(infrastructure.PostgresConnectionString, infrastructure.RedisConnectionString));

        var (status, body) = await GetAsync(app.CreateClient(), "/readyz");

        status.ShouldBe(HttpStatusCode.OK);
        CheckStatus(body, "postgres").ShouldBe("Healthy");
        CheckStatus(body, "redis").ShouldBe("Healthy");
    }

    [Fact]
    public async Task Readiness_Returns503_AndNamesTheFailingDependency_WhenPostgresIsDown()
    {
        await using var app = Api(Settings.UnreachablePostgres, infrastructure.RedisConnectionString);

        var (status, body) = await GetAsync(app.CreateClient(), "/readyz");

        status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        body.GetProperty("status").GetString().ShouldBe("Unhealthy");
        CheckStatus(body, "postgres").ShouldBe("Unhealthy");
        CheckStatus(body, "redis").ShouldBe("Healthy");
    }

    [Fact]
    public async Task Readiness_Returns503_WhenRedisIsDown()
    {
        await using var app = Api(infrastructure.PostgresConnectionString, Settings.UnreachableRedis);

        var (status, body) = await GetAsync(app.CreateClient(), "/readyz");

        status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        CheckStatus(body, "postgres").ShouldBe("Healthy");
        CheckStatus(body, "redis").ShouldBe("Unhealthy");
    }

    [Fact]
    public async Task Readiness_DoesNotLeakDriverErrors()
    {
        await using var app = Api(Settings.UnreachablePostgres, Settings.UnreachableRedis);

        var response = await app.CreateClient().GetAsync(new Uri("/readyz", UriKind.Relative), TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        text.ShouldNotContain("127.0.0.1");
        text.ShouldNotContain("refused", Case.Insensitive);
        text.ShouldNotContain("Exception", Case.Insensitive);
    }

    [Fact]
    public async Task Liveness_IsHealthy_EvenWhenEveryDependencyIsDown()
    {
        await using var app = Api(Settings.UnreachablePostgres, Settings.UnreachableRedis);

        var (status, body) = await GetAsync(app.CreateClient(), "/healthz");

        status.ShouldBe(HttpStatusCode.OK);
        body.GetProperty("status").GetString().ShouldBe("Healthy");
        body.GetProperty("checks").EnumerateObject().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/readyz")]
    public async Task HealthResponses_AreJson_AndNeverCached(string path)
    {
        await using var app = Api(infrastructure.PostgresConnectionString, infrastructure.RedisConnectionString);

        var response = await app.CreateClient().GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");
        response.Headers.CacheControl?.NoStore.ShouldBeTrue();
    }

    [Fact]
    public void Startup_FailsFast_WhenAConnectionStringIsMissing()
    {
        using var app = Api(postgres: null, infrastructure.RedisConnectionString);

        var exception = Should.Throw<OptionsValidationException>(() => app.CreateClient());

        exception.Message.ShouldContain("ConnectionStrings__Postgres");
    }

    private static PulseAppFactory<api::Program> Api(string? postgres, string? redis) =>
        new(Settings.For(postgres, redis));

    private static async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
        var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(json);
        return (response.StatusCode, document.RootElement.Clone());
    }

    private static string? CheckStatus(JsonElement body, string check) =>
        body.GetProperty("checks").GetProperty(check).GetProperty("status").GetString();
}
