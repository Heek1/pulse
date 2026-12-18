using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Prompt versions through the dashboard API (docs/decisions/0048): the prompts of a
/// window with their latest versions, one prompt's versions side by side with each
/// evaluator's pass rate, and the traces of one prompt or version.
/// </summary>
public sealed class PromptApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private DashboardHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        _host = await DashboardHost.StartAsync(infrastructure, _database, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task ThePromptList_ShowsEachPromptsLatestVersionsFirst_WithTheirCostAndLatency()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var twoDaysAgo = Now.AddDays(-2); // 2026-11-30 12:00
        var hourAgo = Now.AddHours(-1); // 2026-12-02 11:00
        await SeedAsync(projectId,
        [
            Call(Guid.NewGuid(), 1, twoDaysAgo, 1_000, "gpt-4.1", "answer_ticket", "3"),
            Call(Guid.NewGuid(), 1, twoDaysAgo.AddSeconds(1), 3_000, "gpt-4.1", "answer_ticket", "3"),
        ], receivedAt: twoDaysAgo);
        await SeedAsync(projectId,
        [
            Call(Guid.NewGuid(), 1, hourAgo, 500, "gpt-4.1", "answer_ticket", "4"),
            Call(Guid.NewGuid(), 1, hourAgo.AddSeconds(1), 700, "gpt-4.1", "answer_ticket", "4") with { Status = SpanStatus.Error },
            Call(Guid.NewGuid(), 1, hourAgo.AddSeconds(2), 900, "my-own-model", "answer_ticket", "4"),
            Call(Guid.NewGuid(), 1, hourAgo, 200, "gpt-4.1", "classify_ticket", null),
            Call(Guid.NewGuid(), 1, hourAgo, 200, "gpt-4.1", null, null),
        ]);

        var week = await octocat.GetJsonAsync($"/v1/projects/{projectId}/prompts", Ct);

        week.GetProperty("from").GetDateTimeOffset().ShouldBe(Now.AddDays(-7));
        var prompts = week.GetProperty("prompts").EnumerateArray().ToList();
        prompts.Select(p => p.GetProperty("name").GetString()).ShouldBe(["answer_ticket", "classify_ticket"]); // the most used first
        var answer = prompts[0];
        (answer.GetProperty("calls").GetInt64(), answer.GetProperty("errors").GetInt64(), answer.GetProperty("versionCount").GetInt32())
            .ShouldBe((5L, 1L, 2));
        answer.GetProperty("costUsd").GetDecimal().ShouldBe(0.024m); // 4 priced calls · (1 000 · $2 + 500 · $8) / 10⁶

        var versions = answer.GetProperty("versions").EnumerateArray().ToList();
        versions.Select(v => v.GetProperty("version").GetString()).ShouldBe(["4", "3"]); // the latest first
        var latest = versions[0];
        (latest.GetProperty("calls").GetInt64(), latest.GetProperty("pricedCalls").GetInt64(), latest.GetProperty("errors").GetInt64())
            .ShouldBe((3L, 2L, 1L));
        (latest.GetProperty("inputTokens").GetInt64(), latest.GetProperty("outputTokens").GetInt64()).ShouldBe((3_000L, 1_500L));
        latest.GetProperty("costUsd").GetDecimal().ShouldBe(0.012m);
        latest.GetProperty("costPerCallUsd").GetDecimal().ShouldBe(0.006m); // the unpriced model's call doesn't make it look cheaper
        latest.GetProperty("avgMs").GetDouble().ShouldBe(700);
        latest.GetProperty("models").EnumerateArray().Select(m => m.GetString()).ShouldBe(["gpt-4.1", "my-own-model"]);
        latest.GetProperty("lastSeen").GetDateTimeOffset().ShouldBe(hourAgo);

        var earlier = versions[1];
        earlier.GetProperty("calls").GetInt64().ShouldBe(2);
        earlier.GetProperty("avgMs").GetDouble().ShouldBe(2_000);
        earlier.GetProperty("p50Ms").GetDouble().ShouldBeInRange(1_000 / 1.1, 1_000 * 1.1);
        earlier.GetProperty("p95Ms").GetDouble().ShouldBeInRange(3_000 / 1.1, 3_000 * 1.1);
        (earlier.GetProperty("firstSeen").GetDateTimeOffset(), earlier.GetProperty("lastSeen").GetDateTimeOffset()).ShouldBe((twoDaysAgo, twoDaysAgo));

        var classify = prompts[1].GetProperty("versions").EnumerateArray().ShouldHaveSingleItem();
        classify.GetProperty("version").ValueKind.ShouldBe(JsonValueKind.Null); // called without a version

        var from = Uri.EscapeDataString(Now.AddDays(-1).ToString("O"));
        var day = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/prompts?from={from}", Ct)).GetProperty("prompts")[0];
        (day.GetProperty("calls").GetInt64(), day.GetProperty("versionCount").GetInt32()).ShouldBe((3L, 1));
        day.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetString()).ShouldBe(["4"]);
    }

    [Fact]
    public async Task OnePromptsVersions_SitSideBySide_WithASeriesAndEachEvaluatorsVerdicts()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var evaluator = (await octocat.SendJsonAsync(
            HttpMethod.Post,
            $"/v1/projects/{projectId}/evaluators",
            new { name = "Mentions a refund", rule = "contains", value = "refund" },
            HttpStatusCode.Created,
            Ct)).GetProperty("id").GetGuid();
        var twoDaysAgo = Now.AddDays(-2);
        var hourAgo = Now.AddHours(-1);
        await SeedAsync(projectId,
        [
            Call(Guid.NewGuid(), 1, twoDaysAgo, 1_000, "gpt-4.1", "answer_ticket", "3", "Your refund is on its way."),
            Call(Guid.NewGuid(), 1, twoDaysAgo.AddSeconds(1), 1_000, "gpt-4.1", "answer_ticket", "3", "We cannot help."),
        ], receivedAt: twoDaysAgo);
        await SeedAsync(projectId,
        [
            Call(Guid.NewGuid(), 1, hourAgo, 500, "gpt-4.1", "answer_ticket", "4", "A refund is coming."),
            Call(Guid.NewGuid(), 1, hourAgo.AddSeconds(1), 500, "gpt-4.1", "answer_ticket", "4", "The refund was sent."),
            Call(Guid.NewGuid(), 1, hourAgo, 500, "gpt-4.1", "classify_ticket", "1", "refund"),
        ]);

        var report = await octocat.GetJsonAsync($"/v1/projects/{projectId}/prompts/versions?name=answer_ticket&interval=1d", Ct);

        report.GetProperty("interval").GetString().ShouldBe("1d");
        var prompt = report.GetProperty("prompt");
        (prompt.GetProperty("name").GetString(), prompt.GetProperty("calls").GetInt64()).ShouldBe(("answer_ticket", 4L));
        prompt.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetString()).ShouldBe(["4", "3"]);

        var series = report.GetProperty("series").EnumerateArray().ToList();
        series.Select(s => s.GetProperty("version").GetString()).ShouldBe(["4", "3"]);
        series.Select(s => s.GetProperty("points").EnumerateArray()
                .Select(p => (p.GetProperty("at").GetDateTimeOffset(), p.GetProperty("calls").GetInt64(), p.GetProperty("costPerCallUsd").GetDecimal()))
                .ToList())
            .ShouldBe([[(UtcDay(Now), 2L, 0.006m)], [(UtcDay(twoDaysAgo), 2L, 0.006m)]]);

        var check = report.GetProperty("evals").EnumerateArray().ShouldHaveSingleItem();
        (check.GetProperty("evaluatorId").GetGuid(), check.GetProperty("name").GetString(), check.GetProperty("kind").GetString())
            .ShouldBe((evaluator, "Mentions a refund", "rule"));
        check.GetProperty("versions").EnumerateArray()
            .Select(v => (v.GetProperty("version").GetString(), v.GetProperty("passed").GetInt64(), v.GetProperty("checked").GetInt64()))
            .ShouldBe([("3", 1L, 2L), ("4", 2L, 2L)]);

        // Without an interval: the finest hourly step that keeps the series short.
        var defaults = await octocat.GetJsonAsync($"/v1/projects/{projectId}/prompts/versions?name=answer_ticket", Ct);
        defaults.GetProperty("prompt").GetProperty("calls").GetInt64().ShouldBe(4);
        defaults.GetProperty("interval").GetString().ShouldNotBe("1m");

        // A prompt that made no calls in the window has nothing to compare.
        var quiet = await octocat.GetJsonAsync($"/v1/projects/{projectId}/prompts/versions?name=summarize", Ct);
        (quiet.GetProperty("prompt").GetProperty("name").GetString(), quiet.GetProperty("prompt").GetProperty("calls").GetInt64())
            .ShouldBe(("summarize", 0L));
        quiet.GetProperty("prompt").GetProperty("versions").GetArrayLength().ShouldBe(0);
        quiet.GetProperty("series").GetArrayLength().ShouldBe(0);
        quiet.GetProperty("evals").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Traces_FilterByPromptAndVersion_AndTheirModelCallsNameThePrompt()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var (older, newer, plain) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId,
        [
            Root(older, Now.AddMinutes(-3)),
            Call(older, 2, Now.AddMinutes(-3), 400, "gpt-4.1", "answer_ticket", "3") with { ParentSpanId = 1 },
            Root(newer, Now.AddMinutes(-2)),
            Call(newer, 2, Now.AddMinutes(-2), 400, "gpt-4.1", "answer_ticket", "4") with { ParentSpanId = 1 },
            Root(plain, Now.AddMinutes(-1)),
            Call(plain, 2, Now.AddMinutes(-1), 400, "gpt-4.1", null, null) with { ParentSpanId = 1 },
        ]);

        async Task<List<string>> ListAsync(string query) =>
            [.. (await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces?{query}", Ct))
                .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("traceId").GetString()!)];

        var (o, n, p) = (older.ToString("N"), newer.ToString("N"), plain.ToString("N"));
        (await ListAsync("")).ShouldBe([p, n, o]);
        (await ListAsync("prompt=answer_ticket")).ShouldBe([n, o]);
        (await ListAsync("prompt=answer_ticket&promptVersion=3")).ShouldBe([o]);
        (await ListAsync("prompt=Answer_Ticket")).ShouldBeEmpty(); // exact, like the model filter
        (await ListAsync("prompt=answer_ticket&model=my-own-model")).ShouldBeEmpty(); // one call has to match both
        var summary = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/summary?prompt=answer_ticket&promptVersion=4", Ct);
        summary.GetProperty("traces").GetInt64().ShouldBe(1);

        var spans = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{n}", Ct)).GetProperty("spans").EnumerateArray().ToList();
        spans[0].GetProperty("prompt").ValueKind.ShouldBe(JsonValueKind.Null);
        var called = spans[1].GetProperty("prompt");
        (called.GetProperty("name").GetString(), called.GetProperty("version").GetString()).ShouldBe(("answer_ticket", "4"));
    }

    [Fact]
    public async Task Outsiders_SeeNoPrompts()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, [Call(Guid.NewGuid(), 1, Now.AddMinutes(-1), 400, "gpt-4.1", "answer_ticket", "4")]);
        var hubot = await _host.SignInAsync(2, "hubot", Ct);

        string[] paths =
        [
            $"/v1/projects/{projectId}/prompts",
            $"/v1/projects/{projectId}/prompts?from=bogus",
            $"/v1/projects/{projectId}/prompts/versions?name=answer_ticket",
            $"/v1/projects/{projectId}/prompts/versions",
            $"/v1/projects/{projectId}/traces?prompt=answer_ticket",
        ];
        foreach (var path in paths)
        {
            await ShouldBeProblemAsync(await hubot.GetAsync(path, Ct), HttpStatusCode.NotFound, "not_found");
        }
    }

    [Theory]
    [InlineData("prompts?from=2026-01-01T00:00:00Z", "from")]
    [InlineData("prompts/versions", "name")]
    [InlineData("prompts/versions?name=a&name=b", "name")]
    [InlineData("prompts/versions?name=line%0Abreak", "name")]
    [InlineData("prompts/versions?name=answer_ticket&interval=15m", "interval")]
    [InlineData("prompts/versions?name=answer_ticket&interval=1h&from=2026-11-01T00:00:00Z", "interval")]
    [InlineData("traces?promptVersion=4", "promptVersion")]
    [InlineData("traces/summary?prompt=a%01b", "prompt")]
    public async Task InvalidParameters_AreRejected(string path, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await ShouldBeProblemAsync(
            await octocat.GetAsync($"/v1/projects/{projectId}/{path}", Ct), HttpStatusCode.BadRequest, "validation_failed");

        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task ANameOverItsLimit_IsRejected()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        foreach (var path in new[] { $"prompts/versions?name={new string('n', 129)}", $"traces?prompt={new string('n', 129)}", $"traces?prompt=a&promptVersion={new string('v', 65)}" })
        {
            await ShouldBeProblemAsync(await octocat.GetAsync($"/v1/projects/{projectId}/{path}", Ct), HttpStatusCode.BadRequest, "validation_failed");
        }
    }

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans, DateTimeOffset? receivedAt = null) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), receivedAt ?? Now, spans)], Ct));

    private static IngestSpan Root(Guid trace, DateTimeOffset start) =>
        new(trace, 1, null, SpanKind.Agent, "support", start, start.AddSeconds(1), SpanStatus.Ok, null,
            null, null, null, null, null, null, null, new IngestTrace("support", null, null, [], null));

    /// <summary>A model call of 1 000 input and 500 output tokens, made with a prompt when one is named.</summary>
    private static IngestSpan Call(
        Guid trace, long spanId, DateTimeOffset start, double milliseconds, string model, string? prompt, string? version, string? output = null)
    {
        var attributes = new Dictionary<string, string>();
        if (prompt is not null)
        {
            attributes["gen_ai.prompt.name"] = prompt;
        }

        if (version is not null)
        {
            attributes["gen_ai.prompt.version"] = version;
        }

        return new IngestSpan(
            trace, spanId, null, SpanKind.Llm, "chat", start, start.AddMilliseconds(milliseconds), SpanStatus.Ok, null,
            "openai", model, 1_000, 500,
            null,
            output is null ? null : JsonSerializer.SerializeToElement(output),
            attributes.Count == 0 ? null : JsonSerializer.SerializeToElement(attributes),
            null);
    }

    private static DateTimeOffset UtcDay(DateTimeOffset at) => new(at.UtcDateTime.Date, TimeSpan.Zero);

    private static async Task<JsonElement> ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.ShouldBe(status, text);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
            var problem = JsonDocument.Parse(text).RootElement.Clone();
            problem.GetProperty("code").GetString().ShouldBe(code);
            return problem;
        }
    }
}
