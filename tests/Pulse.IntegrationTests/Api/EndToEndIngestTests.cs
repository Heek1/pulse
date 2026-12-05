extern alias api;
extern alias worker;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>The whole data path: SDK request → API → Redis stream → worker → PostgreSQL.</summary>
public sealed class EndToEndIngestTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private Dictionary<string, string?> _settings = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        _settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
            ["Pulse:Worker:IdleDelayMilliseconds"] = "20",
        };
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task ASpanSentToTheApi_IsStoredByTheWorker_WithItsCost()
    {
        await using var apiHost = new PulseAppFactory<api::Program>(_settings);
        var key = await CreateProjectWithKeyAsync(apiHost);
        await using var workerHost = new PulseAppFactory<worker::Program>(_settings);
        _ = workerHost.Services; // starts the worker's background services

        using var client = apiHost.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/spans", UriKind.Relative))
        {
            Content = new StringContent(Batch(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var dataSource = apiHost.Services.GetRequiredService<NpgsqlDataSource>();
        var stored = await WaitForAsync(dataSource, "SELECT count(*) FROM traces", expected: 1);
        stored.ShouldBeTrue("the worker did not store the trace within 20 seconds");

        await using var command = dataSource.CreateCommand("SELECT span_count, total_cost_usd, name FROM traces");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        reader.GetInt32(0).ShouldBe(2);
        // gpt-4.1-mini seed price $0.40 / $1.60 per million tokens: (1 000·0.40 + 600·1.60) / 10⁶ = $0.00136.
        reader.GetDecimal(1).ShouldBe(0.00136m);
        reader.GetString(2).ShouldBe("answer_ticket");
    }

    private static async Task<bool> WaitForAsync(NpgsqlDataSource dataSource, string sql, long expected)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            await using var command = dataSource.CreateCommand(sql);
            if ((long)(await command.ExecuteScalarAsync(Ct))! == expected)
            {
                return true;
            }

            await Task.Delay(100, Ct);
        }

        return false;
    }

    private static async Task<string> CreateProjectWithKeyAsync(PulseAppFactory<api::Program> app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var organization = new Organization { Id = Guid.CreateVersion7(), Name = "Acme" };
        var project = new Project { Id = Guid.CreateVersion7(), OrganizationId = organization.Id, Name = "Bot", Slug = "bot", RetentionDays = 30 };
        db.AddRange(organization, project);
        await db.SaveChangesAsync(Ct);
        return (await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().IssueAsync(project.Id, "e2e", AuditActor.CommandLine, Ct)).Key;
    }

    private static string Batch()
    {
        var now = DateTimeOffset.UtcNow;
        object[] spans =
        [
            new
            {
                traceId = "0af7651916cd43dd8448eb211c80319c", spanId = "00000000000000a1", kind = "agent", name = "answer_ticket",
                startedAt = now.AddSeconds(-3), endedAt = now.AddSeconds(-1), status = "ok",
                trace = new { name = "answer_ticket", userRef = "user-7" },
            },
            new
            {
                traceId = "0af7651916cd43dd8448eb211c80319c", spanId = "00000000000000a2", parentSpanId = "00000000000000a1",
                kind = "llm", name = "chat.completions", startedAt = now.AddSeconds(-2), endedAt = now.AddSeconds(-1.5), status = "ok",
                provider = "openai", model = "gpt-4.1-mini", inputTokens = 1_000, outputTokens = 600,
            },
        ];
        return JsonSerializer.Serialize(new { spans });
    }
}
