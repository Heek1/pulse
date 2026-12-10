extern alias api;
extern alias worker;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Ingest;
using Pulse.Data.Live;
using Pulse.Data.Redis;
using Pulse.Data.Tenancy;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;
using SpanStreamConsumer = worker::Pulse.Worker.SpanStreamConsumer;
using WorkerMetrics = worker::Pulse.Worker.WorkerMetrics;
using WorkerOptions = worker::Pulse.Worker.WorkerOptions;

namespace Pulse.IntegrationTests.Security;

/// <summary>
/// Adversarial tests of the tenant boundary on the write path: whatever one
/// project's key sends, it must never reach, change or slow down another project.
/// (Read-path isolation is tested with the query API.)
/// </summary>
public sealed class TenantIsolationTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string SharedTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private TestDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync(infrastructure);

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task AKey_OnlyEverWritesIntoItsOwnProject()
    {
        await using var app = CreateApp();
        var a = await ProjectWithKeyAsync(app, "tenant-a");
        var b = await ProjectWithKeyAsync(app, "tenant-b");

        (await PostAsync(app, a.Key, Batch(spans: 2))).ShouldBe(HttpStatusCode.Accepted);
        await DrainAsync(app);

        (await CountAsync(app, "spans", a.Project)).ShouldBe(2);
        (await CountAsync(app, "traces", a.Project)).ShouldBe(1);
        (await CountAsync(app, "spans", b.Project)).ShouldBe(0);
        (await CountAsync(app, "traces", b.Project)).ShouldBe(0);
        (await CountAsync(app, "rollups_minute", b.Project)).ShouldBe(0);
    }

    [Fact]
    public async Task TheSameTraceIdInTwoProjects_StaysTwoSeparateTraces()
    {
        await using var app = CreateApp();
        var a = await ProjectWithKeyAsync(app, "tenant-a");
        var b = await ProjectWithKeyAsync(app, "tenant-b");

        (await PostAsync(app, a.Key, Batch(spans: 2))).ShouldBe(HttpStatusCode.Accepted);
        (await PostAsync(app, b.Key, Batch(spans: 2))).ShouldBe(HttpStatusCode.Accepted);
        await DrainAsync(app);

        (await CountAsync(app, "spans", a.Project)).ShouldBe(2);
        (await CountAsync(app, "spans", b.Project)).ShouldBe(2);
        (await ScalarAsync<int>(app, "SELECT span_count FROM traces WHERE project_id = @project", a.Project)).ShouldBe(2);
        (await ScalarAsync<int>(app, "SELECT span_count FROM traces WHERE project_id = @project", b.Project)).ShouldBe(2);
    }

    [Fact]
    public async Task RevokingOneProjectsKey_LeavesOtherProjectsWorking()
    {
        await using var app = CreateApp();
        var a = await ProjectWithKeyAsync(app, "tenant-a");
        var b = await ProjectWithKeyAsync(app, "tenant-b");

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var issuer = scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>();
            (await issuer.RevokeAsync(b.Project, a.KeyId, AuditActor.CommandLine, Ct)).ShouldBeFalse(); // another project cannot revoke it
            (await issuer.RevokeAsync(a.Project, a.KeyId, AuditActor.CommandLine, Ct)).ShouldBeTrue();
        }

        (await PostAsync(app, a.Key, Batch(spans: 1))).ShouldBe(HttpStatusCode.Unauthorized);
        (await PostAsync(app, b.Key, Batch(spans: 1))).ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task OneProjectsRateLimit_DoesNotThrottleAnother()
    {
        await using var app = CreateApp(("Pulse:Ingest:KeyBurst", "1"), ("Pulse:Ingest:KeyRequestsPerSecond", "0.01"));
        var a = await ProjectWithKeyAsync(app, "tenant-a");
        var b = await ProjectWithKeyAsync(app, "tenant-b");

        (await PostAsync(app, a.Key, Batch(spans: 1))).ShouldBe(HttpStatusCode.Accepted);
        (await PostAsync(app, a.Key, Batch(spans: 1))).ShouldBe(HttpStatusCode.TooManyRequests);
        (await PostAsync(app, b.Key, Batch(spans: 1))).ShouldBe(HttpStatusCode.Accepted);
    }

    private PulseAppFactory<api::Program> CreateApp(params (string Key, string Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
        };
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        return new PulseAppFactory<api::Program>(settings);
    }

    private static async Task<Tenant> ProjectWithKeyAsync(PulseAppFactory<api::Program> app, string slug)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var project = await new ProjectProvisioner(db, TimeProvider.System, new AuditLog(db, TimeProvider.System)).EnsureProjectAsync(slug, Ct);
        var issued = await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().IssueAsync(project, "test", AuditActor.CommandLine, Ct);
        return new Tenant(project, issued.Id, issued.Key);
    }

    private static async Task<HttpStatusCode> PostAsync(PulseAppFactory<api::Program> app, string key, string body)
    {
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/spans", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    /// <summary>Runs the worker's consumer over everything queued.</summary>
    private static async Task DrainAsync(PulseAppFactory<api::Program> app)
    {
        var consumer = new SpanStreamConsumer(
            app.Services.GetRequiredService<IConnectionMultiplexer>(),
            app.Services.GetRequiredService<RedisKeys>(),
            app.Services.GetRequiredService<ISpanBatchWriter>(),
            app.Services.GetRequiredService<DeadLetterStore>(),
            app.Services.GetRequiredService<LivePublisher>(),
            new WorkerMetrics(app.Services.GetRequiredService<IMeterFactory>()),
            TimeProvider.System,
            Options.Create(new WorkerOptions()),
            NullLogger<SpanStreamConsumer>.Instance);
        await consumer.EnsureGroupAsync();
        while (await consumer.ProcessNextAsync(Ct) > 0)
        {
        }
    }

    private static Task<long> CountAsync(PulseAppFactory<api::Program> app, string table, Guid project) =>
        ScalarAsync<long>(app, $"SELECT count(*) FROM {table} WHERE project_id = @project", project);

    private static async Task<T> ScalarAsync<T>(PulseAppFactory<api::Program> app, string sql, Guid project)
    {
#pragma warning disable CA2100 // Table names are constants in this file.
        await using var command = app.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("project", project);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static string Batch(int spans)
    {
        var now = DateTimeOffset.UtcNow;
        var items = Enumerable.Range(1, spans).Select(i => new Dictionary<string, object?>
        {
            ["traceId"] = SharedTraceId,
            ["spanId"] = i.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
            ["kind"] = "llm",
            ["name"] = "chat",
            ["startedAt"] = now.AddSeconds(-2),
            ["endedAt"] = now.AddSeconds(-1),
            ["status"] = "ok",
            ["provider"] = "openai",
            ["model"] = "gpt-4.1",
            ["inputTokens"] = 10,
            ["outputTokens"] = 5,
        });
        return JsonSerializer.Serialize(new { spans = items });
    }

    private sealed record Tenant(Guid Project, Guid KeyId, string Key);
}
