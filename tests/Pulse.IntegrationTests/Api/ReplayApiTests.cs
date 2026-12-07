extern alias api;

using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;
using ReplayHttp = api::Pulse.Api.Replay.ReplayHttp;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Replay (decision 0035): an owner re-runs a recorded call on another model, or with
/// an edited prompt, with the project's own key, and sees both sides; every run is
/// audited without content, rate-limited, and failures are told in Pulse's words.
/// </summary>
public sealed class ReplayApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private static readonly Guid Trace = Guid.Parse("0193a0b4-1111-7000-8000-00000000abcd");
    private static readonly string TraceHex = Trace.ToString("N");

    private readonly FakeProviders _providers = new();
    private TestDatabase _database = null!;
    private DashboardHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    /// <summary>Key-shaped values built at run time, so no literal in the source looks like a secret.</summary>
    private static string Key(string label) => $"test-{label}-{new string('k', 24)}-9z9z";

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        _host = await StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task AnOwner_ReplaysACall_OnACheaperModel_SeesBothSides_AndTheRunIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Call("""{"messages":[{"role":"system","content":"Be brief."},{"role":"user","content":"Where is my order?"}]}"""));
        var key = Key("openai");
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/openai", new { key }, HttpStatusCode.OK, Ct);

        var preview = await octocat.GetJsonAsync(Path(projectId), Ct);
        (preview.GetProperty("provider").GetString(), preview.GetProperty("model").GetString()).ShouldBe(("openai", "gpt-4.1"));
        preview.GetProperty("maxTokens").GetInt32().ShouldBe(256);
        preview.GetProperty("problem").ValueKind.ShouldBe(JsonValueKind.Null);
        preview.GetProperty("prompt").GetProperty("system").GetString().ShouldBe("Be brief.");

        var result = await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), new { provider = "openai", model = "gpt-4.1-mini" }, HttpStatusCode.OK, Ct);

        var original = result.GetProperty("original");
        (original.GetProperty("model").GetString(), original.GetProperty("output").GetString()).ShouldBe(("gpt-4.1", "It ships tomorrow."));
        (original.GetProperty("inputTokens").GetInt64(), original.GetProperty("outputTokens").GetInt64()).ShouldBe((1_000L, 500L));
        original.GetProperty("costUsd").GetDecimal().ShouldBe(0.006m);
        original.GetProperty("durationMs").GetDouble().ShouldBe(1_200d);
        original.GetProperty("finishReason").GetString().ShouldBe("stop");
        var replay = result.GetProperty("replay");
        (replay.GetProperty("provider").GetString(), replay.GetProperty("model").GetString()).ShouldBe(("openai", "gpt-4.1-mini-2025-04-14"));
        replay.GetProperty("output").GetString().ShouldBe("Tomorrow.");
        (replay.GetProperty("inputTokens").GetInt64(), replay.GetProperty("outputTokens").GetInt64()).ShouldBe((1_000L, 100L));
        replay.GetProperty("costUsd").GetDecimal().ShouldBe(0.00056m); // 1,000 x $0.40 + 100 x $1.60 per million
        replay.GetProperty("finishReason").GetString().ShouldBe("stop");
        (result.GetProperty("edited").GetBoolean(), result.GetProperty("maxTokens").GetInt32()).ShouldBe((false, 256));

        var sent = _providers.Requests.ShouldHaveSingleItem();
        sent.Uri.ShouldBe(new Uri("https://api.openai.com/v1/chat/completions"));
        sent.Headers["Authorization"].ShouldBe($"Bearer {key}");
        sent.Headers["User-Agent"].ShouldStartWith("Pulse-Replay/1");
        sent.Json.GetProperty("model").GetString().ShouldBe("gpt-4.1-mini");
        sent.Json.GetProperty("max_completion_tokens").GetInt32().ShouldBe(256);
        sent.Json.GetProperty("messages").EnumerateArray().Select(m => (m.GetProperty("role").GetString(), m.GetProperty("content").GetString()))
            .ShouldBe([("system", "Be brief."), ("user", "Where is my order?")]);

        var log = await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct);
        var entry = log.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        entry.GetProperty("action").GetString().ShouldBe("replay.run");
        entry.GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldNotBeNull().OrderBy(d => d.Key, StringComparer.Ordinal).ShouldBe(new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["traceId"] = TraceHex,
            ["spanId"] = "0000000000000002",
            ["provider"] = "openai",
            ["model"] = "gpt-4.1-mini",
            ["maxTokens"] = "256",
            ["edited"] = "false",
        });
        log.GetRawText().ShouldNotContain("Where is my order");
        log.GetRawText().ShouldNotContain(key);
    }

    [Fact]
    public async Task AnEditedPrompt_GoesToAnthropic_ThroughItsSdk_WithTheGivenTokenLimit()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Call("""{"messages":[{"role":"user","content":"Where is my order?"}]}"""));
        var key = Key("anthropic");
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/anthropic", new { key }, HttpStatusCode.OK, Ct);
        _providers.AnthropicBody = FakeAnthropic.Message("Demain.").Replace("claude-opus-5-5", "claude-haiku-5-5", StringComparison.Ordinal);
        var body = new
        {
            provider = "anthropic",
            model = "claude-haiku-5-5",
            maxTokens = 300,
            system = "Answer in French.",
            messages = new[] { new { role = "user", text = "Where is my order?" }, new { role = "assistant", text = "Which order?" }, new { role = "user", text = "Number 42." } },
        };

        var result = await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), body, HttpStatusCode.OK, Ct);

        (result.GetProperty("edited").GetBoolean(), result.GetProperty("maxTokens").GetInt32()).ShouldBe((true, 300));
        result.GetProperty("prompt").GetProperty("messages").GetArrayLength().ShouldBe(3);
        var replay = result.GetProperty("replay");
        (replay.GetProperty("output").GetString(), replay.GetProperty("finishReason").GetString()).ShouldBe(("Demain.", "end_turn"));
        replay.GetProperty("costUsd").GetDecimal().ShouldBe(0.00012m); // 900 x $0.10 + 60 x $0.50 per million
        var sent = _providers.Requests.ShouldHaveSingleItem();
        sent.Uri.ShouldBe(new Uri("https://api.anthropic.com/v1/messages"));
        sent.Headers["Authorization"].ShouldBe($"Bearer {key}"); // the SDK sends an API key as a bearer token
        sent.Json.GetProperty("model").GetString().ShouldBe("claude-haiku-5-5");
        sent.Json.GetProperty("max_tokens").GetInt32().ShouldBe(300);
        sent.Json.GetProperty("system").GetString().ShouldBe("Answer in French.");
        sent.Json.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("role").GetString()).ShouldBe(["user", "assistant", "user"]);
        sent.Body.ShouldContain("Number 42.");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "key_rejected", 502)]
    [InlineData(HttpStatusCode.NotFound, "refused", 502)]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", 502)]
    [InlineData(HttpStatusCode.InternalServerError, "provider_error", 502)]
    [InlineData(HttpStatusCode.Redirect, "provider_error", 502)]
    [InlineData(HttpStatusCode.GatewayTimeout, "timeout", 504)]
    public async Task AProviderFailure_IsToldInPulsesOwnWords(HttpStatusCode status, string failure, int expected)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Call("""{"messages":[{"role":"user","content":"Where is my order?"}]}"""));
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/openai", new { key = Key("openai") }, HttpStatusCode.OK, Ct);
        _providers.OpenAiStatus = status;
        _providers.OpenAiBody = """{"error":{"message":"Incorrect API key provided: test-****9z9z. Your prompt was: Where is my order?"}}""";

        var problem = await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), new { provider = "openai", model = "gpt-4.1-mini" }, (HttpStatusCode)expected, Ct);

        (problem.GetProperty("code").GetString(), problem.GetProperty("failure").GetString()).ShouldBe(("replay_failed", failure));
        problem.GetRawText().ShouldNotContain("Incorrect API key");
        problem.GetRawText().ShouldNotContain("9z9z");
    }

    [Fact]
    public async Task WithoutAUsableKey_OrATextPrompt_ReplayExplainsWhy_AndCallsNoOne()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Call("""{"messages":[{"role":"user","content":"Where is my order?"}]}"""));
        var body = new { provider = "openai", model = "gpt-4.1-mini" };

        (await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), body, HttpStatusCode.Conflict, Ct))
            .GetProperty("code").GetString().ShouldBe("provider_key_missing");

        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/openai", new { key = Key("openai") }, HttpStatusCode.OK, Ct);
        await _host.WithDatabaseAsync(db => db.Database.ExecuteSqlAsync(
            $"UPDATE provider_keys SET key_protected = 'not-a-ciphertext' WHERE project_id = {projectId}", Ct));
        (await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), body, HttpStatusCode.Conflict, Ct))
            .GetProperty("code").GetString().ShouldBe("provider_key_unreadable");

        var image = Guid.Parse("0193a0b4-2222-7000-8000-00000000abcd");
        await SeedAsync(projectId, Call(
            """{"messages":[{"role":"user","content":[{"type":"text","text":"What is this?"},{"type":"image_url","image_url":{"url":"https://example.com/a.png"}}]}]}""",
            image));
        var imagePath = $"/v1/projects/{projectId}/traces/{image:N}/spans/0000000000000002/replay";
        var preview = await octocat.GetJsonAsync(imagePath, Ct);
        preview.GetProperty("prompt").ValueKind.ShouldBe(JsonValueKind.Null);
        preview.GetProperty("problem").GetString()!.ShouldContain("images");
        (await octocat.SendJsonAsync(HttpMethod.Post, imagePath, body, HttpStatusCode.UnprocessableEntity, Ct))
            .GetProperty("code").GetString().ShouldBe("replay_unsupported");

        using (var missing = await octocat.SendAsync(HttpMethod.Post, $"/v1/projects/{projectId}/traces/{TraceHex}/spans/0000000000000009/replay", body, Ct))
        {
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        _providers.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task OwnersReplay_MembersOnlyPreview_AndOutsidersSeeNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        await SeedAsync(projectId, Call("""{"messages":[{"role":"user","content":"Where is my order?"}]}"""));
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/openai", new { key = Key("openai") }, HttpStatusCode.OK, Ct);
        var body = new { provider = "openai", model = "gpt-4.1-mini" };

        (await mona.GetJsonAsync(Path(projectId), Ct)).GetProperty("prompt").GetProperty("messages").GetArrayLength().ShouldBe(1);
        (await mona.SendJsonAsync(HttpMethod.Post, Path(projectId), body, HttpStatusCode.Forbidden, Ct)).GetProperty("code").GetString().ShouldBe("forbidden");
        using (var response = await hubot.GetAsync(Path(projectId), Ct))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        await hubot.SendJsonAsync(HttpMethod.Post, Path(projectId), body, HttpStatusCode.NotFound, Ct);
        _providers.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Replays_AreRateLimitedPerProject()
    {
        await _host.DisposeAsync();
        _host = await StartAsync(new() { ["Pulse:Replay:RunsPerMinute"] = "2" });
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Call("""{"messages":[{"role":"user","content":"Where is my order?"}]}"""));
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/openai", new { key = Key("openai") }, HttpStatusCode.OK, Ct);
        var body = new { provider = "openai", model = "gpt-4.1-mini" };

        await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), body, HttpStatusCode.OK, Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), body, HttpStatusCode.OK, Ct);
        using var limited = await octocat.SendAsync(HttpMethod.Post, Path(projectId), body, Ct);

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.ShouldNotBeNull();
        _providers.Requests.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("""{"model":"gpt-4.1-mini"}""", "provider")]
    [InlineData("""{"provider":"google","model":"gemini-2.5-pro"}""", "provider")]
    [InlineData("""{"provider":"openai"}""", "model")]
    [InlineData("""{"provider":"openai","model":"gpt 4.1"}""", "model")]
    [InlineData("""{"provider":"openai","model":"gpt-4.1-mini","maxTokens":0}""", "maxTokens")]
    [InlineData("""{"provider":"openai","model":"gpt-4.1-mini","maxTokens":8193}""", "maxTokens")]
    [InlineData("""{"provider":"openai","model":"gpt-4.1-mini","messages":[]}""", "messages")]
    [InlineData("""{"provider":"openai","model":"gpt-4.1-mini","messages":[{"role":"system","text":"x"}]}""", "messages")]
    [InlineData("""{"provider":"openai","model":"gpt-4.1-mini","messages":[{"role":"user","text":" "}]}""", "messages")]
    [InlineData("""{"provider":"openai","model":"gpt-4.1-mini","messages":[{"role":"user","text":"Hi"},{"role":"assistant","text":"Hello"}]}""", "messages")]
    public async Task Run_RejectsInvalidRequests(string json, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Call("""{"messages":[{"role":"user","content":"Where is my order?"}]}"""));
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/openai", new { key = Key("openai") }, HttpStatusCode.OK, Ct);

        var problem = await octocat.SendJsonAsync(HttpMethod.Post, Path(projectId), JsonDocument.Parse(json).RootElement, HttpStatusCode.BadRequest, Ct);

        problem.GetProperty("code").GetString().ShouldBe("validation_failed");
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(problem.GetRawText());
        _providers.Requests.ShouldBeEmpty();
    }

    private static string Path(Guid projectId) => $"/v1/projects/{projectId}/traces/{TraceHex}/spans/0000000000000002/replay";

    private Task<DashboardHost> StartAsync(Dictionary<string, string?>? settings = null) => DashboardHost.StartAsync(
        infrastructure,
        _database,
        Ct,
        settings: settings,
        services: services => services.AddHttpClient(ReplayHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => _providers));

    /// <summary>An agent step and its OpenAI call on gpt-4.1, with the given prompt.</summary>
    private List<IngestSpan> Call(string input, Guid? trace = null)
    {
        var id = trace ?? Trace;
        var start = Now.AddMinutes(-5);
        using var prompt = JsonDocument.Parse(input);
        using var output = JsonDocument.Parse("""{"role":"assistant","content":"It ships tomorrow."}""");
        using var attributes = JsonDocument.Parse("""{"gen_ai.request.max_tokens":256,"gen_ai.response.finish_reasons":"stop"}""");
        var root = new IngestSpan(
            id, 1, null, SpanKind.Agent, "answer_ticket", start, start.AddSeconds(2), SpanStatus.Ok, null,
            null, null, null, null, null, null, null, new IngestTrace("answer_ticket", null, null, [], null));
        var call = new IngestSpan(
            id, 2, 1, SpanKind.Llm, "chat.completions", start.AddMilliseconds(100), start.AddMilliseconds(1_300), SpanStatus.Ok, null,
            "openai", "gpt-4.1", 1_000, 500, prompt.RootElement.Clone(), output.RootElement.Clone(), attributes.RootElement.Clone(), null);
        return [root, call];
    }

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), Now, spans)], Ct));
}
