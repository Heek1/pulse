extern alias api;

using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ask;
using Pulse.Data.Ingest;
using Pulse.Hosting.Telemetry;
using Pulse.IntegrationTests.Infrastructure;
using ClaudeAskReader = api::Pulse.Api.Ask.ClaudeAskReader;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Ask Pulse with a model (docs/decisions/0029), against a fake Messages API: only
/// the question and the priced models' names are sent, the answer passes the
/// allow-list before anyone sees it, and questions are limited per user and per
/// instance. Without a key there is no model, and the dashboard uses its rules.
/// </summary>
public sealed class AskApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string FakeKey = "fake-anthropic-key-for-tests";

    private readonly FakeAnthropic _anthropic = new();
    private TestDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync(infrastructure);

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        _anthropic.Dispose();
    }

    [Fact]
    public async Task WithoutAKey_ThereIsNoModel_AndQuestionsAreNotRead()
    {
        await using var host = await DashboardHost.StartAsync(infrastructure, _database, Ct);
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        (await octocat.GetJsonAsync("/v1/ask", Ct)).GetProperty("model").ValueKind.ShouldBe(JsonValueKind.Null);
        var problem = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/ask", new { question = "errors today" }, HttpStatusCode.NotFound, Ct);
        problem.GetProperty("code").GetString().ShouldBe("ask_model_off");

        using var anonymous = await host.Browser().GetAsync("/v1/ask", Ct);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AQuestion_BecomesAQuery_FromOnlyTheQuestionAndTheModelNames()
    {
        await using var host = await StartAsync();
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        _anthropic.Body = FakeAnthropic.Message("""
            { "window": "7d", "status": "error", "provider": "OpenAI", "model": "gpt-4.1-mini", "tags": ["beta"],
              "sort": "slowest", "answer": "list", "limit": 5, "unsupported": "by weekday" }
            """);

        (await octocat.GetJsonAsync("/v1/ask", Ct)).GetProperty("model").GetString().ShouldBe("claude-opus-5-5");
        var answer = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/projects/{projectId}/ask", new { question = "  slowest failed gpt-4.1-mini calls this week, by weekday " }, HttpStatusCode.OK, Ct);

        var query = answer.GetProperty("query");
        (query.GetProperty("window").GetString(), query.GetProperty("status").GetString(), query.GetProperty("provider").GetString())
            .ShouldBe(("7d", "error", "openai"));
        (query.GetProperty("model").GetString(), query.GetProperty("sort").GetString(), query.GetProperty("limit").GetInt32())
            .ShouldBe(("gpt-4.1-mini", "slowest", 5));
        query.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ShouldBe(["beta"]);
        query.GetProperty("answer").GetString().ShouldBe("list");
        answer.GetProperty("unsupported").GetString().ShouldBe("by weekday");
        answer.GetProperty("model").GetString().ShouldBe("claude-opus-5-5");

        var sent = _anthropic.Requests.ShouldHaveSingleItem();
        (sent.Method, sent.Uri.AbsolutePath).ShouldBe((HttpMethod.Post, "/v1/messages"));
        sent.Headers["Authorization"].ShouldBe($"Bearer {FakeKey}");
        sent.Headers["anthropic-beta"].ShouldBe("server-side-fallback-2026-07-01");

        // The request holds the instructions, the priced models and the question: nothing from a trace.
        var body = sent.Json;
        body.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["model", "max_tokens", "system", "messages", "output_config", "fallbacks"], ignoreOrder: true);
        body.GetProperty("model").GetString().ShouldBe("claude-opus-5-5");
        var models = await host.WithDatabaseAsync(async _ =>
            (await host.App.Services.GetRequiredService<PriceCatalog>().GetAsync(Ct)).Current(host.Time.GetUtcNow()).Select(p => (p.Provider, p.Model)));
        body.GetProperty("system").GetString().ShouldBe(AskPrompt.System(models));
        var message = body.GetProperty("messages").EnumerateArray().ShouldHaveSingleItem();
        message.GetProperty("role").GetString().ShouldBe("user");
        message.GetProperty("content").GetString().ShouldBe(AskPrompt.Question("slowest failed gpt-4.1-mini calls this week, by weekday"));
        var output = body.GetProperty("output_config");
        output.GetProperty("effort").GetString().ShouldBe("low");
        output.GetProperty("format").GetProperty("type").GetString().ShouldBe("json_schema");
        output.GetProperty("format").GetProperty("schema").GetRawText().ShouldBe(JsonDocument.Parse(AskPrompt.OutputSchema).RootElement.GetRawText());
    }

    [Fact]
    public async Task TheModelCall_IsAGenAiClientSpan_WithoutTheQuestion()
    {
        const string Question = "which customer complained about refunds";
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PulseTelemetry.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.DisplayName.StartsWith("chat ", StringComparison.Ordinal))
                {
                    lock (spans)
                    {
                        spans.Add(activity);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await using var host = await StartAsync();
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var path = $"/v1/projects/{(await octocat.PersonalAsync(Ct)).ProjectId}/ask";

        _anthropic.Body = FakeAnthropic.Message("""{ "window": "24h" }""");
        await octocat.SendJsonAsync(HttpMethod.Post, path, new { question = Question }, HttpStatusCode.OK, Ct);
        _anthropic.Status = HttpStatusCode.InternalServerError;
        await octocat.SendJsonAsync(HttpMethod.Post, path, new { question = Question }, HttpStatusCode.BadGateway, Ct);

        Activity[] recorded;
        lock (spans)
        {
            recorded = [.. spans];
        }

        recorded.Length.ShouldBe(2);
        var read = recorded[0];
        (read.DisplayName, read.Kind, read.Status).ShouldBe(("chat claude-opus-5-5", ActivityKind.Client, ActivityStatusCode.Unset));
        read.GetTagItem("gen_ai.operation.name").ShouldBe("chat");
        read.GetTagItem("gen_ai.provider.name").ShouldBe("anthropic");
        read.GetTagItem("gen_ai.request.model").ShouldBe("claude-opus-5-5");
        read.GetTagItem("gen_ai.usage.input_tokens").ShouldBe(900L);
        read.GetTagItem("gen_ai.usage.output_tokens").ShouldBe(60L);
        ((string[])read.GetTagItem("gen_ai.response.finish_reasons")!).ShouldBe(["end_turn"]);

        var failed = recorded[1];
        failed.Status.ShouldBe(ActivityStatusCode.Error);
        failed.GetTagItem("error.type").ShouldNotBeNull();

        // The question is the user's own text: it never goes on a span.
        foreach (var span in recorded)
        {
            span.TagObjects.ShouldAllBe(tag => !(tag.Value ?? "").ToString()!.Contains("refunds", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("""{ "window": "7d", "sql": "DROP TABLE traces" }""")]
    [InlineData("""{ "window": "365d" }""")]
    [InlineData("""{ "window": "24h", "limit": 10000 }""")]
    public async Task AnAnswerOutsideTheAllowList_IsNeverUsed(string answer)
    {
        await using var host = await StartAsync();
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        _anthropic.Body = FakeAnthropic.Message(answer);

        var problem = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/ask", new { question = "errors" }, HttpStatusCode.BadGateway, Ct);

        problem.GetProperty("code").GetString().ShouldBe("ask_model_invalid");
        problem.TryGetProperty("query", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task DeclinedAndFailedReadings_AreReported_SoTheDashboardFallsBackToItsRules()
    {
        await using var host = await StartAsync();
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var path = $"/v1/projects/{(await octocat.PersonalAsync(Ct)).ProjectId}/ask";

        _anthropic.Body = FakeAnthropic.Message("I can't help with that.", stopReason: "refusal");
        (await octocat.SendJsonAsync(HttpMethod.Post, path, new { question = "errors" }, HttpStatusCode.UnprocessableEntity, Ct))
            .GetProperty("code").GetString().ShouldBe("ask_model_declined");

        _anthropic.Body = FakeAnthropic.Message("""{ "window": """, stopReason: "max_tokens");
        (await octocat.SendJsonAsync(HttpMethod.Post, path, new { question = "errors" }, HttpStatusCode.BadGateway, Ct))
            .GetProperty("code").GetString().ShouldBe("ask_model_failed");

        _anthropic.Body = FakeAnthropic.Message("Here are your errors.");
        (await octocat.SendJsonAsync(HttpMethod.Post, path, new { question = "errors" }, HttpStatusCode.BadGateway, Ct))
            .GetProperty("code").GetString().ShouldBe("ask_model_failed");

        (_anthropic.Status, _anthropic.Body) = (HttpStatusCode.InternalServerError, """{"type":"error","error":{"type":"api_error","message":"boom"}}""");
        (await octocat.SendJsonAsync(HttpMethod.Post, path, new { question = "errors" }, HttpStatusCode.BadGateway, Ct))
            .GetProperty("code").GetString().ShouldBe("ask_model_failed");
    }

    [Fact]
    public async Task Questions_AreChecked_AndOnlyMembersMayAsk()
    {
        await using var host = await StartAsync();
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var hubot = await host.SignInAsync(2, "hubot", Ct);
        var path = $"/v1/projects/{(await octocat.PersonalAsync(Ct)).ProjectId}/ask";

        foreach (var question in new[] { "", "   ", new string('a', AskRules.MaxQuestionLength + 1), "errors\u0000" })
        {
            (await octocat.SendJsonAsync(HttpMethod.Post, path, new { question }, HttpStatusCode.BadRequest, Ct))
                .GetProperty("code").GetString().ShouldBe("validation_failed");
        }

        (await octocat.SendJsonAsync(HttpMethod.Post, path, null, HttpStatusCode.BadRequest, Ct))
            .GetProperty("code").GetString().ShouldBe("validation_failed");
        (await hubot.SendJsonAsync(HttpMethod.Post, path, new { question = "errors" }, HttpStatusCode.NotFound, Ct))
            .GetProperty("code").GetString().ShouldBe("not_found");
        _anthropic.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Questions_AreLimited_PerUserAndForTheWholeInstance()
    {
        await using var host = await StartAsync(new()
        {
            ["Pulse:Ask:QuestionsPerMinute"] = "2",
            ["Pulse:Ask:InstanceQuestionsPerMinute"] = "3",
        });
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var hubot = await host.SignInAsync(2, "hubot", Ct);
        var octocatPath = $"/v1/projects/{(await octocat.PersonalAsync(Ct)).ProjectId}/ask";
        var hubotPath = $"/v1/projects/{(await hubot.PersonalAsync(Ct)).ProjectId}/ask";
        _anthropic.Body = FakeAnthropic.Message("""{ "window": "24h", "sort": "newest", "answer": "list" }""");

        await octocat.SendJsonAsync(HttpMethod.Post, octocatPath, new { question = "errors" }, HttpStatusCode.OK, Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, octocatPath, new { question = "errors" }, HttpStatusCode.OK, Ct);
        using (var limited = await octocat.SendAsync(HttpMethod.Post, octocatPath, new { question = "errors" }, Ct))
        {
            limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter!.Delta!.Value.ShouldBeGreaterThan(TimeSpan.Zero);
        }

        // hubot has questions of their own left, until the instance has none.
        await hubot.SendJsonAsync(HttpMethod.Post, hubotPath, new { question = "errors" }, HttpStatusCode.OK, Ct);
        (await hubot.SendJsonAsync(HttpMethod.Post, hubotPath, new { question = "errors" }, HttpStatusCode.TooManyRequests, Ct))
            .GetProperty("code").GetString().ShouldBe("rate_limited");
        _anthropic.Requests.Count.ShouldBe(3);
    }

    private Task<DashboardHost> StartAsync(Dictionary<string, string?>? settings = null)
    {
        settings ??= [];
        settings["Pulse:Ask:AnthropicApiKey"] = FakeKey;
        return DashboardHost.StartAsync(
            infrastructure,
            _database,
            Ct,
            settings: settings,
            services: services => services.AddHttpClient(ClaudeAskReader.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _anthropic));
    }
}
