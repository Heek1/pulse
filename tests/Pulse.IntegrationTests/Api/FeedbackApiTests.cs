using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Feedback;
using Pulse.Core.Ingest;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// User feedback from an app's request to what the dashboard reads (docs/decisions/0051):
/// on traces, sessions, prompt versions and the export, and as a series of its own.
/// </summary>
public sealed class FeedbackApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task Feedback_IsStoredAtOnce_AndShownWithItsTrace()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = await KeyAsync(projectId);
        var (liked, disliked, unrated) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId, [Root(liked, Now.AddMinutes(-3)), Root(disliked, Now.AddMinutes(-2)), Root(unrated, Now.AddMinutes(-1))]);

        await SendAsync(key, liked, "up");
        await SendAsync(key, disliked, "up");
        await SendAsync(key, disliked, "down", "It answered another question.");

        var items = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces", Ct)).GetProperty("items").EnumerateArray().ToList();
        items.Select(i => Rating(i)).ShouldBe([null, ("down", "It answered another question."), ("up", null)]);
        items[1].GetProperty("feedback").GetProperty("ratedAt").GetDateTimeOffset().ShouldBe(Now);

        var trace = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{disliked:N}", Ct)).GetProperty("trace");
        Rating(trace).ShouldBe(("down", "It answered another question."));

        async Task<List<string>> ListAsync(string feedback)
        {
            var page = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces?feedback={feedback}", Ct);
            var ids = page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("traceId").GetString()!).ToList();
            var totals = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/summary?feedback={feedback}", Ct);
            totals.GetProperty("traces").GetInt64().ShouldBe(ids.Count);
            return ids;
        }

        (await ListAsync("up")).ShouldBe([liked.ToString("N")]);
        (await ListAsync("down")).ShouldBe([disliked.ToString("N")]);
        (await ListAsync("any")).ShouldBe([disliked.ToString("N"), liked.ToString("N")]);
        (await ListAsync("comment")).ShouldBe([disliked.ToString("N")]);

        await SendAsync(key, disliked, "none");
        (await ListAsync("any")).ShouldBe([liked.ToString("N")]);
    }

    [Fact]
    public async Task ASession_CountsItsRatedTraces_AndShowsEachTurns()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = await KeyAsync(projectId);
        var (first, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId,
        [
            Root(first, Now.AddMinutes(-3), "chat-1"),
            Root(second, Now.AddMinutes(-2), "chat-1"),
            Root(third, Now.AddMinutes(-1), "chat-1"),
            Root(Guid.NewGuid(), Now.AddMinutes(-9), "chat-2"),
        ]);
        await SendAsync(key, first, "up");
        await SendAsync(key, third, "down", "Rude.");

        var sessions = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions", Ct)).GetProperty("items").EnumerateArray().ToList();
        sessions.Select(s => (
                s.GetProperty("sessionRef").GetString(),
                s.GetProperty("traces").GetInt64(),
                s.GetProperty("ratedUp").GetInt64(),
                s.GetProperty("ratedDown").GetInt64()))
            .ShouldBe([("chat-1", 3L, 1L, 1L), ("chat-2", 1L, 0L, 0L)]);

        var session = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions/turns?session=chat-1", Ct);
        session.GetProperty("session").GetProperty("ratedDown").GetInt64().ShouldBe(1);
        session.GetProperty("turns").EnumerateArray().Select(t => Rating(t.GetProperty("trace"))).ShouldBe([("up", null), null, ("down", "Rude.")]);
    }

    [Fact]
    public async Task OnePromptsVersions_ComeWithTheRatingsOfTheirTraces()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = await KeyAsync(projectId);
        var (old, both, latest, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId,
        [
            Call(old, 1, Now.AddHours(-3), "answer_ticket", "3"),
            Call(both, 1, Now.AddHours(-2), "answer_ticket", "3"),
            Call(both, 2, Now.AddHours(-2), "answer_ticket", "4"),
            Call(both, 3, Now.AddHours(-2), "answer_ticket", "4"), // a second call doesn't rate twice
            Call(latest, 1, Now.AddHours(-1), "answer_ticket", "4"),
            Call(other, 1, Now.AddHours(-1), "classify_ticket", null),
        ]);
        await SendAsync(key, old, "down");
        await SendAsync(key, both, "up");
        await SendAsync(key, latest, "up");
        await SendAsync(key, other, "down");

        async Task<List<(string?, long, long)>> RatingsAsync(string name) =>
            [.. (await octocat.GetJsonAsync($"/v1/projects/{projectId}/prompts/versions?name={name}", Ct))
                .GetProperty("ratings").EnumerateArray()
                .Select(r => (r.GetProperty("version").GetString(), r.GetProperty("up").GetInt64(), r.GetProperty("down").GetInt64()))];

        (await RatingsAsync("answer_ticket")).ShouldBe([("4", 2L, 0L), ("3", 1L, 1L)]);
        (await RatingsAsync("classify_ticket")).ShouldBe([(null, 0L, 1L)]);
        (await RatingsAsync("never_used")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Metrics_CountARatingWhenTheAnswerWasGiven()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = await KeyAsync(projectId);
        var (yesterday, today, alsoToday, tooOld) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId, [Root(tooOld, Now.AddDays(-9))], Now.AddDays(-9));
        await SeedAsync(projectId, [Root(yesterday, Now.AddDays(-1))], Now.AddDays(-1));
        await SeedAsync(projectId, [Root(today, Now.AddHours(-2)), Root(alsoToday, Now.AddHours(-1))]);

        // Every click is today's; the ratings count on the days of the answers.
        await SendAsync(key, tooOld, "down");
        await SendAsync(key, yesterday, "down", "Slow.");
        await SendAsync(key, today, "up", "Great.");
        await SendAsync(key, alsoToday, "up");
        await SendAsync(key, Guid.NewGuid(), "down"); // no such trace, so far

        var metrics = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/feedback?interval=1d", Ct);

        metrics.GetProperty("from").GetDateTimeOffset().ShouldBe(Now.AddDays(-7));
        metrics.GetProperty("interval").GetString().ShouldBe("1d");
        (metrics.GetProperty("up").GetInt64(), metrics.GetProperty("down").GetInt64(), metrics.GetProperty("comments").GetInt64())
            .ShouldBe((2L, 1L, 2L));
        var midnight = new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero);
        metrics.GetProperty("series").EnumerateArray()
            .Select(p => (p.GetProperty("at").GetDateTimeOffset(), p.GetProperty("up").GetInt64(), p.GetProperty("down").GetInt64()))
            .ShouldBe([(midnight.AddDays(-1), 0L, 1L), (midnight, 2L, 0L)]);
    }

    [Fact]
    public async Task AnExport_CarriesFeedback_AndItsCommentOnlyWithContent()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var key = await KeyAsync(projectId);
        var (rated, unrated) = (Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId, [Root(rated, Now.AddMinutes(-2)), Root(unrated, Now.AddMinutes(-1))]);
        await SendAsync(key, rated, "down", "Wrong city.");

        async Task<List<JsonElement>> ExportAsync(string query)
        {
            using var response = await octocat.Browser.SendAsync(
                HttpMethod.Get,
                $"/v1/projects/{projectId}/export?{query}",
                request => request.Headers.Add("Sec-Fetch-Site", "same-origin"),
                Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            return [.. (await response.Content.ReadAsStringAsync(Ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())];
        }

        var all = await ExportAsync("");
        all.Count.ShouldBe(2);
        Rating(all[0]).ShouldBe(("down", "Wrong city."));
        all[1].GetProperty("feedback").ValueKind.ShouldBe(JsonValueKind.Null);

        var bare = (await ExportAsync("content=false&feedback=down")).ShouldHaveSingleItem().GetProperty("feedback");
        bare.GetProperty("rating").GetString().ShouldBe("down");
        bare.TryGetProperty("comment", out _).ShouldBeFalse();
        (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit", Ct))
            .GetProperty("items")[0].GetProperty("details").GetProperty("filters").GetString().ShouldBe("feedback=down");
    }

    [Fact]
    public async Task AKey_RatesOnlyInItsOwnProject_AndOutsidersReadNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var hubot = await _host.SignInAsync(2, "hubot", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var (_, otherId) = await hubot.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        await SeedAsync(projectId, [Root(trace, Now.AddMinutes(-1))]);

        await SendAsync(await KeyAsync(otherId), trace, "down", "Not yours to rate.");

        var item = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces", Ct)).GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        item.GetProperty("feedback").ValueKind.ShouldBe(JsonValueKind.Null);
        await ShouldBeProblemAsync(
            await hubot.GetAsync($"/v1/projects/{projectId}/metrics/feedback", Ct), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task ARequest_NeedsAKey_AndIsCheckedStrictly()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = await KeyAsync(projectId);
        var trace = Guid.NewGuid().ToString("N");

        await ShouldBeProblemAsync(await PostAsync(null, $$"""{"traceId":"{{trace}}","rating":"up"}"""), HttpStatusCode.Unauthorized, "unauthorized");
        await ShouldBeProblemAsync(
            await PostAsync(key, $$"""{"traceId":"{{trace}}","rating":"up","projectId":"x"}"""), HttpStatusCode.BadRequest, "invalid_json");
        await ShouldBeProblemAsync(await PostAsync(key, "null"), HttpStatusCode.BadRequest, "validation_failed");
        var invalid = await ShouldBeProblemAsync(
            await PostAsync(key, """{"traceId":"abc","rating":"great"}"""), HttpStatusCode.BadRequest, "validation_failed");
        invalid.GetProperty("errors").EnumerateObject().Select(e => e.Name).ShouldBe(["traceId", "rating"], ignoreOrder: true);
        await ShouldBeProblemAsync(
            await PostAsync(key, $$"""{"traceId":"{{trace}}","rating":"up","comment":"{{new string('a', FeedbackRules.MaxBodyBytes)}}"}"""),
            HttpStatusCode.RequestEntityTooLarge,
            "payload_too_large");
    }

    [Theory]
    [InlineData("traces?feedback=great", "feedback")]
    [InlineData("traces/summary?feedback=up&feedback=down", "feedback")]
    [InlineData("metrics/feedback?interval=15m", "interval")]
    [InlineData("metrics/feedback?from=2026-01-01T00:00:00Z", "from")]
    public async Task InvalidParameters_AreRejected(string path, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await ShouldBeProblemAsync(
            await octocat.GetAsync($"/v1/projects/{projectId}/{path}", Ct), HttpStatusCode.BadRequest, "validation_failed");

        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task FeedbackAndSpans_HaveRateLimitsOfTheirOwn()
    {
        await using var host = await DashboardHost.StartAsync(infrastructure, _database, Ct, settings: new Dictionary<string, string?>
        {
            ["Pulse:Ingest:KeyBurst"] = "1",
            ["Pulse:Ingest:KeyRequestsPerSecond"] = "0.01",
        });
        var octocat = await host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = await KeyAsync(projectId, host);
        var body = $$"""{"traceId":"{{Guid.NewGuid():N}}","rating":"up"}""";

        (await PostAsync(key, body, host)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        using var limited = await PostAsync(key, body, host);
        limited.Headers.RetryAfter.ShouldNotBeNull();
        await ShouldBeProblemAsync(limited, HttpStatusCode.TooManyRequests, "rate_limited");

        // The key's spans still pass its own limit: this body is read and refused for what it says.
        await ShouldBeProblemAsync(await PostAsync(key, """{"spans":[]}""", host, "/v1/spans"), HttpStatusCode.BadRequest, "validation_failed");
    }

    private async Task<string> KeyAsync(Guid projectId, DashboardHost? host = null)
    {
        var key = "";
        await (host ?? _host).WithServicesAsync(async services =>
            key = (await services.GetRequiredService<ApiKeyIssuer>().IssueAsync(projectId, "test", AuditActor.CommandLine, Ct)).Key);
        return key;
    }

    private async Task SendAsync(string key, Guid trace, string rating, string? comment = null)
    {
        using var response = await PostAsync(key, JsonSerializer.Serialize(new { traceId = trace.ToString("N"), rating, comment }));
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBeEmpty();
    }

    private async Task<HttpResponseMessage> PostAsync(string? key, string body, DashboardHost? host = null, string path = "/v1/feedback")
    {
        using var client = (host ?? _host).App.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return await client.SendAsync(request, Ct);
    }

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans, DateTimeOffset? receivedAt = null) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), receivedAt ?? Now, spans)], Ct));

    private static IngestSpan Root(Guid trace, DateTimeOffset start, string? session = null) =>
        new(trace, 1, null, SpanKind.Agent, "support", start, start.AddSeconds(1), SpanStatus.Ok, null,
            null, null, null, null, null, null, null, new IngestTrace("support", null, session, [], null));

    private static IngestSpan Call(Guid trace, long spanId, DateTimeOffset start, string prompt, string? version)
    {
        var attributes = new Dictionary<string, string> { ["gen_ai.prompt.name"] = prompt };
        if (version is not null)
        {
            attributes["gen_ai.prompt.version"] = version;
        }

        return new IngestSpan(
            trace, spanId, null, SpanKind.Llm, "chat", start, start.AddMilliseconds(400), SpanStatus.Ok, null,
            "openai", "gpt-4.1", 1_000, 500, null, null, JsonSerializer.SerializeToElement(attributes), null);
    }

    private static (string, string?)? Rating(JsonElement trace) => trace.GetProperty("feedback") is { ValueKind: JsonValueKind.Object } feedback
        ? (feedback.GetProperty("rating").GetString()!, feedback.GetProperty("comment").GetString())
        : null;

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
