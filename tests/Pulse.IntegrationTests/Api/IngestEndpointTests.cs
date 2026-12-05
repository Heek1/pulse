extern alias api;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;

namespace Pulse.IntegrationTests.Api;

public sealed class IngestEndpointTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private PulseAppFactory<api::Program> _app = null!;
    private string _key = null!;
    private Guid _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        _app = CreateApp();
        (_project, _key) = await CreateProjectWithKeyAsync(_app);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task ValidBatch_IsAccepted_AndQueuedForTheKeysProject()
    {
        using var response = await PostAsync(_app, _key, JsonBody(Batch(2)));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ReadJsonAsync(response)).GetProperty("accepted").GetInt32().ShouldBe(2);

        var entry = (await StreamEntriesAsync(_app)).ShouldHaveSingleItem();
        ((string?)entry["v"]).ShouldBe("1");
        ((string?)entry["project"]).ShouldBe(_project.ToString("N"));
        var envelope = JsonSerializer.Deserialize<IngestEnvelope>((byte[])entry["body"]!, IngestJson.Envelope)!;
        envelope.ProjectId.ShouldBe(_project);
        envelope.RetentionDays.ShouldBe((short)7);
        envelope.Spans.Count.ShouldBe(2);
        envelope.Spans[0].Model.ShouldBe("gpt-4.1");
    }

    [Fact]
    public async Task MissingKey_Returns401_WithABearerChallenge()
    {
        using var response = await PostAsync(_app, key: null, JsonBody(Batch(1)));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().ShouldBe("Bearer realm=\"pulse\"");
        await ShouldBeProblemAsync(response, "unauthorized");
    }

    [Fact]
    public async Task WrongKey_Returns401_WithInvalidTokenError()
    {
        using var response = await PostAsync(_app, "pk_aaaaaaaaaa_" + new string('a', 52), JsonBody(Batch(1)));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().ShouldContain("error=\"invalid_token\"");
        (await StreamEntriesAsync(_app)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"projectId":"0193a5a0000070008000000000000001","spans":[]}""", "$.projectId")]
    [InlineData("""{"spans":[{"projectId":"0193a5a0000070008000000000000001"}]}""", "$.spans[0].projectId")]
    public async Task ClientSuppliedProjectFields_AreRejected(string body, string path)
    {
        using var response = await PostAsync(_app, _key, JsonBody(body));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await ShouldBeProblemAsync(response, "invalid_json");
        problem.GetProperty("detail").GetString()!.ShouldContain(path);
        (await StreamEntriesAsync(_app)).ShouldBeEmpty();
    }

    [Fact]
    public async Task InvalidSpans_Return400_WithFieldPaths()
    {
        var body = Batch(1).Replace("\"kind\":\"llm\"", "\"kind\":\"robot\"", StringComparison.Ordinal);

        using var response = await PostAsync(_app, _key, JsonBody(body));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await ShouldBeProblemAsync(response, "validation_failed");
        problem.GetProperty("errors").GetProperty("spans[0].kind")[0].GetString()!.ShouldContain("llm, tool");
    }

    [Fact]
    public async Task GzipBodies_AreAccepted()
    {
        using var response = await PostAsync(_app, _key, GzipBody(Encoding.UTF8.GetBytes(Batch(3))));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ReadJsonAsync(response)).GetProperty("accepted").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task GzipBombs_AreStoppedAtTheDecompressedLimit()
    {
        // ~5 MiB of whitespace compresses to a few kilobytes.
        var bomb = Encoding.UTF8.GetBytes("{\"spans\":[" + new string(' ', 5 * 1024 * 1024) + "]}");
        using var content = GzipBody(bomb);
        content.Headers.ContentLength!.Value.ShouldBeLessThan(64 * 1024);

        using var response = await PostAsync(_app, _key, content);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        await ShouldBeProblemAsync(response, "payload_too_large");
    }

    [Fact]
    public async Task OversizedBodies_Return413()
    {
        var body = "{\"spans\":[" + new string(' ', IngestLimits.MaxBodyBytes) + "]}";

        using var response = await PostAsync(_app, _key, JsonBody(body));

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task WrongMediaTypeOrEncoding_Returns415()
    {
        using var text = new StringContent(Batch(1), Encoding.UTF8, "text/plain");
        using var textResponse = await PostAsync(_app, _key, text);
        textResponse.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);

        using var brotli = JsonBody(Batch(1));
        brotli.Headers.ContentEncoding.Add("br");
        using var brotliResponse = await PostAsync(_app, _key, brotli);
        brotliResponse.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
        await ShouldBeProblemAsync(brotliResponse, "unsupported_media_type");
    }

    [Fact]
    public async Task PerKeyRateLimit_Returns429_WithRetryAfter()
    {
        await using var app = CreateApp(("Pulse:Ingest:KeyBurst", "2"), ("Pulse:Ingest:KeyRequestsPerSecond", "0.01"));
        var (_, key) = await CreateProjectWithKeyAsync(app);

        (await PostAsync(app, key, JsonBody(Batch(1)))).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await PostAsync(app, key, JsonBody(Batch(1)))).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        using var limited = await PostAsync(app, key, JsonBody(Batch(1)));

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeGreaterThan(1);
        await ShouldBeProblemAsync(limited, "rate_limited");
    }

    [Fact]
    public async Task FullStream_Returns429_SoTheSdkKeepsTheBatch()
    {
        await using var app = CreateApp(("Pulse:Ingest:MaxBacklog", "1"), ("Pulse:Ingest:BackpressureRetryAfterSeconds", "7"));
        var (_, key) = await CreateProjectWithKeyAsync(app);

        (await PostAsync(app, key, JsonBody(Batch(1)))).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        using var refused = await PostAsync(app, key, JsonBody(Batch(1)));

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(7));
        await ShouldBeProblemAsync(refused, "backpressure");
        (await StreamEntriesAsync(app)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RepeatedInvalidKeys_AreRefusedBeforeVerification()
    {
        await using var app = CreateApp(("Pulse:Ingest:AuthFailuresPerMinute", "3"));
        var (_, key) = await CreateProjectWithKeyAsync(app);
        var wrong = "pk_bbbbbbbbbb_" + new string('b', 52);

        for (var i = 0; i < 3; i++)
        {
            (await PostAsync(app, wrong, JsonBody(Batch(1)))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using var throttled = await PostAsync(app, wrong, JsonBody(Batch(1)));
        throttled.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        throttled.Headers.RetryAfter.ShouldNotBeNull();
        await ShouldBeProblemAsync(throttled, "too_many_auth_failures");

        // The budget is per client address, so this client is blocked even with a valid key.
        (await PostAsync(app, key, JsonBody(Batch(1)))).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task RedisOutage_Returns503_WithRetryAfter()
    {
        await using var app = new PulseAppFactory<api::Program>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = Settings.UnreachableRedis,
        });

        using var response = await PostAsync(app, _key, JsonBody(Batch(1)));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.ShouldNotBeNull();
        var problem = await ShouldBeProblemAsync(response, "unavailable");
        problem.TryGetProperty("exception", out _).ShouldBeFalse();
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

    private static async Task<(Guid Project, string Key)> CreateProjectWithKeyAsync(PulseAppFactory<api::Program> app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);

        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var organization = new Organization { Id = Guid.CreateVersion7(), Name = "Acme" };
        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            OrganizationId = organization.Id,
            Name = "Support bot",
            Slug = $"bot-{Guid.NewGuid():N}"[..16],
            RetentionDays = 7,
        };
        db.AddRange(organization, project);
        await db.SaveChangesAsync(Ct);

        var issued = await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().IssueAsync(project.Id, "test", AuditActor.CommandLine, Ct);
        return (project.Id, issued.Key);
    }

    private static async Task<HttpResponseMessage> PostAsync(PulseAppFactory<api::Program> app, string? key, HttpContent content)
    {
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/spans", UriKind.Relative)) { Content = content };
        if (key is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<List<Dictionary<string, RedisValue>>> StreamEntriesAsync(PulseAppFactory<api::Program> app)
    {
        var keys = app.Services.GetRequiredService<RedisKeys>();
        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var entries = await redis.StreamRangeAsync(keys.SpanStream);
        return [.. entries.Select(e => e.Values.ToDictionary(v => (string)v.Name!, v => v.Value, StringComparer.Ordinal))];
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> ShouldBeProblemAsync(HttpResponseMessage response, string code)
    {
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await ReadJsonAsync(response);
        problem.GetProperty("code").GetString().ShouldBe(code);
        problem.GetProperty("status").GetInt32().ShouldBe((int)response.StatusCode);
        return problem;
    }

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static ByteArrayContent GzipBody(byte[] payload)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(payload);
        }

        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    private static string Batch(int spans)
    {
        var now = DateTimeOffset.UtcNow;
        var items = Enumerable.Range(1, spans).Select(i => new Dictionary<string, object?>
        {
            ["traceId"] = "4bf92f3577b34da6a3ce929d0e0e4736",
            ["spanId"] = i.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
            ["kind"] = "llm",
            ["name"] = "chat.completions",
            ["startedAt"] = now.AddSeconds(-2),
            ["endedAt"] = now.AddSeconds(-1),
            ["status"] = "ok",
            ["provider"] = "openai",
            ["model"] = "gpt-4.1",
            ["inputTokens"] = 120,
            ["outputTokens"] = 40,
        });
        return JsonSerializer.Serialize(new { spans = items });
    }
}
