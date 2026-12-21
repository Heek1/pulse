using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Sessions through the dashboard API (docs/decisions/0049): the traces that share a
/// session grouped into one row, the totals over them, and one session read turn by turn.
/// </summary>
public sealed class SessionApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task TheList_GroupsTracesByTheirSession_LatestActivityFirst()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId,
        [
            .. Turn("chat-1", Now.AddMinutes(-30), user: "user-42"),
            .. Turn("chat-1", Now.AddMinutes(-20), user: "user-42", failed: true),
            .. Turn("chat-1", Now.AddMinutes(-10), user: null),
            .. Turn("chat-2", Now.AddMinutes(-5), user: "user-7"),
            .. Turn(null, Now.AddMinutes(-1), user: "user-7"),
        ]);

        var list = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions", Ct);

        Refs(list).ShouldBe(["chat-2", "chat-1"]);
        list.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        var chat = list.GetProperty("items")[1];
        chat.GetProperty("userRef").GetString().ShouldBe("user-42"); // the latest trace that names a user
        chat.GetProperty("startedAt").GetDateTimeOffset().ShouldBe(Now.AddMinutes(-30));
        chat.GetProperty("endedAt").GetDateTimeOffset().ShouldBe(Now.AddMinutes(-10).AddSeconds(3));
        chat.GetProperty("durationMs").GetDouble().ShouldBe(1_203_000);
        (chat.GetProperty("traces").GetInt64(), chat.GetProperty("errorTraces").GetInt64()).ShouldBe((3L, 1L));
        (chat.GetProperty("inputTokens").GetInt64(), chat.GetProperty("outputTokens").GetInt64()).ShouldBe((3_000L, 1_500L));
        chat.GetProperty("costUsd").GetDecimal().ShouldBe(0.018m); // 3 · (1 000 · $2 + 500 · $8) / 10⁶
    }

    [Fact]
    public async Task TheList_CountsOnlyTheTracesOfItsWindow_AndCanBeSortedAndNarrowed()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var yesterday = Now.AddHours(-30);
        await SeedAsync(projectId, Turn("long", yesterday, user: "user-1"), receivedAt: yesterday);
        await SeedAsync(projectId,
        [
            .. Turn("long", Now.AddHours(-3), user: "user-1"),
            .. Turn("long", Now.AddHours(-2), user: "user-1"),
            .. Turn("dear", Now.AddHours(-1), user: "user-2", outputTokens: 5_000),
            .. Turn("broken", Now.AddMinutes(-1), user: "user-1", failed: true),
        ]);

        async Task<List<string>> ListAsync(string query) =>
            Refs(await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions?{query}", Ct));

        (await ListAsync("sort=busiest")).ShouldBe(["long", "broken", "dear"]); // ties by latest activity
        (await ListAsync("sort=costliest&limit=1")).ShouldBe(["dear"]);
        (await ListAsync("status=error")).ShouldBe(["broken"]);
        (await ListAsync("status=ok")).ShouldBe(["dear", "long"]);
        (await ListAsync("user=user-1")).ShouldBe(["broken", "long"]);
        (await ListAsync("user=user-3")).ShouldBeEmpty();

        async Task<long> TracesOfLongAsync(string query) =>
            (await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions?{query}", Ct)).GetProperty("items").EnumerateArray()
                .Single(s => s.GetProperty("sessionRef").GetString() == "long").GetProperty("traces").GetInt64();

        (await TracesOfLongAsync("status=ok")).ShouldBe(2);
        (await TracesOfLongAsync($"from={Uri.EscapeDataString(Now.AddDays(-7).ToString("O"))}")).ShouldBe(3);
    }

    [Fact]
    public async Task Pages_CoverEverySessionOnce_EvenWhenTheyEndTogether()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var together = Now.AddMinutes(-10);
        string[] refs = ["a", "B", "день", "z 🌧", "b"];
        await SeedAsync(projectId, [.. refs.SelectMany(r => Turn(r, together)), .. Turn("latest", Now.AddMinutes(-1))]);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions?limit=2&cursor={cursor}", Ct);
            seen.AddRange(Refs(page));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null && seen.Count < 20);

        seen[0].ShouldBe("latest");
        seen.Count.ShouldBe(6);
        seen.ShouldBe(["latest", .. refs], ignoreOrder: true);
    }

    [Fact]
    public async Task TheSummary_TotalsTheSessionsTheListShows()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var empty = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions/summary", Ct);
        (empty.GetProperty("sessions").GetInt64(), empty.GetProperty("traces").GetInt64(), empty.GetProperty("costUsd").GetDecimal())
            .ShouldBe((0L, 0L, 0m));

        await SeedAsync(projectId,
        [
            .. Turn("chat-1", Now.AddMinutes(-30)),
            .. Turn("chat-1", Now.AddMinutes(-20), failed: true),
            .. Turn("chat-2", Now.AddMinutes(-5)),
            .. Turn(null, Now.AddMinutes(-1)),
        ]);

        var all = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions/summary", Ct);
        (all.GetProperty("sessions").GetInt64(), all.GetProperty("errorSessions").GetInt64(), all.GetProperty("traces").GetInt64())
            .ShouldBe((2L, 1L, 3L));
        all.GetProperty("costUsd").GetDecimal().ShouldBe(0.018m);
        all.GetProperty("to").GetDateTimeOffset().ShouldBe(Now);

        var failed = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions/summary?status=error", Ct);
        (failed.GetProperty("sessions").GetInt64(), failed.GetProperty("traces").GetInt64()).ShouldBe((1L, 2L));
    }

    [Fact]
    public async Task ASession_ReadsAsAConversation_OldestFirst()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var lastWeek = Now.AddDays(-7);
        await SeedAsync(projectId, Turn("chat 1/ї", lastWeek, asked: "Where is my order?", answered: "On its way."), receivedAt: lastWeek);
        var failed = Turn("chat 1/ї", Now.AddMinutes(-9), asked: "Still nothing.", failed: true);
        failed.Add(failed[1] with
        {
            SpanId = 3,
            Name = "classify",
            EndedAt = failed[1].StartedAt.AddMilliseconds(200),
            Status = SpanStatus.Ok,
            ErrorMessage = null,
            Output = Json("""{"content":"shipping"}"""),
        });
        await SeedAsync(projectId,
        [
            .. failed,
            .. Turn("chat 1/ї", Now.AddMinutes(-8), rootInput: """{"ticket":"Hello?"}""", asked: "Rewrite: Hello?", answered: "Sorry! It arrives today."),
            .. Turn("chat-2", Now.AddMinutes(-7), asked: "Unrelated", answered: "Yes"),
        ]);

        var session = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions/turns?session={Uri.EscapeDataString("chat 1/ї")}", Ct);

        // The whole conversation, not only the last 24 hours of it.
        var totals = session.GetProperty("session");
        (totals.GetProperty("sessionRef").GetString(), totals.GetProperty("traces").GetInt64(), totals.GetProperty("errorTraces").GetInt64())
            .ShouldBe(("chat 1/ї", 3L, 1L));
        totals.GetProperty("startedAt").GetDateTimeOffset().ShouldBe(lastWeek);
        session.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        session.GetProperty("turns").EnumerateArray()
            .Select(t => (t.GetProperty("asked").GetString(), t.GetProperty("answered").GetString()))
            .ShouldBe([
                ("Where is my order?", "On its way."),
                ("Still nothing.", null), // its last call failed, and an earlier step is not the answer
                ("Hello?", "Sorry! It arrives today."), // the root's input, before the call's
            ]);
        var trace = session.GetProperty("turns")[1].GetProperty("trace");
        (trace.GetProperty("status").GetString(), trace.GetProperty("sessionRef").GetString()).ShouldBe(("error", "chat 1/ї"));
        trace.GetProperty("models").EnumerateArray().Select(m => m.GetString()).ShouldBe(["gpt-4.1"]);

        var recent = await octocat.GetJsonAsync(
            $"/v1/projects/{projectId}/sessions/turns?session={Uri.EscapeDataString("chat 1/ї")}&from={Uri.EscapeDataString(Now.AddHours(-1).ToString("O"))}", Ct);
        recent.GetProperty("session").GetProperty("traces").GetInt64().ShouldBe(2);
        recent.GetProperty("turns").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task ALongSession_ComesFiftyTurnsAtATime()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, [.. Enumerable.Range(0, 60).SelectMany(i => Turn("chat", Now.AddMinutes(i - 60), asked: $"Question {i}"))]);

        var first = await octocat.GetJsonAsync($"/v1/projects/{projectId}/sessions/turns?session=chat", Ct);
        first.GetProperty("session").GetProperty("traces").GetInt64().ShouldBe(60);
        first.GetProperty("turns").GetArrayLength().ShouldBe(50);
        first.GetProperty("turns")[0].GetProperty("asked").GetString().ShouldBe("Question 0");

        var second = await octocat.GetJsonAsync(
            $"/v1/projects/{projectId}/sessions/turns?session=chat&cursor={first.GetProperty("nextCursor").GetString()}", Ct);
        second.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        second.GetProperty("turns").EnumerateArray().Select(t => t.GetProperty("asked").GetString())
            .ShouldBe(Enumerable.Range(50, 10).Select(i => $"Question {i}"));
    }

    [Fact]
    public async Task SessionsOfAnotherProject_AreNotFound()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Turn("chat", Now.AddMinutes(-1)));
        var hubot = await _host.SignInAsync(2, "hubot", Ct);
        var (_, otherProject) = await hubot.PersonalAsync(Ct);

        foreach (var path in (string[])["sessions", "sessions/summary", "sessions/turns?session=chat", "sessions?sort=nonsense"])
        {
            await ShouldBeProblemAsync(await hubot.GetAsync($"/v1/projects/{projectId}/{path}", Ct), HttpStatusCode.NotFound, "not_found");
        }

        await ShouldBeProblemAsync(
            await hubot.GetAsync($"/v1/projects/{otherProject}/sessions/turns?session=chat", Ct), HttpStatusCode.NotFound, "not_found");
        Refs(await hubot.GetJsonAsync($"/v1/projects/{otherProject}/sessions", Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task InvalidParameters_AreRejected()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        (string Path, string Field)[] invalid =
        [
            ("sessions?sort=newest", "sort"),
            ("sessions?status=failed", "status"),
            ("sessions?limit=101", "limit"),
            ("sessions?cursor=nonsense", "cursor"),
            ("sessions?sort=busiest&cursor=AAZhpT5NEMBjaGF0LTE", "cursor"), // a real one, but only recent has pages
            ("sessions?user=a%00b", "user"),
            ("sessions/summary?from=2026-01-01T00:00:00Z&to=2026-12-01T00:00:00Z", "from"),
            ("sessions/turns", "session"),
            ("sessions/turns?session=chat&cursor=nonsense", "cursor"),
            ("sessions/turns?session=chat&from=soon", "from"),
        ];

        foreach (var (path, field) in invalid)
        {
            var problem = await ShouldBeProblemAsync(
                await octocat.GetAsync($"/v1/projects/{projectId}/{path}", Ct), HttpStatusCode.BadRequest, "validation_failed");
            problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(path);
        }
    }

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans, DateTimeOffset? receivedAt = null) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), receivedAt ?? Now, spans)], Ct));

    /// <summary>One trace of a session: a three-second agent step with one model call in it.</summary>
    private static List<IngestSpan> Turn(
        string? session, DateTimeOffset start, string? user = null, bool failed = false, int outputTokens = 500,
        string? rootInput = null, string? asked = null, string? answered = null)
    {
        var trace = Guid.NewGuid();
        var root = new IngestSpan(
            trace, 1, null, SpanKind.Agent, "answer_ticket", start, start.AddSeconds(3), SpanStatus.Ok, null,
            null, null, null, null, Json(rootInput), Json("""{"status":"answered"}"""), null,
            new IngestTrace("answer_ticket", user, session, [], null));
        var call = new IngestSpan(
            trace, 2, 1, SpanKind.Llm, "final_answer", start.AddMilliseconds(100), start.AddSeconds(2),
            failed ? SpanStatus.Error : SpanStatus.Ok, failed ? "rate limited" : null,
            "openai", "gpt-4.1", 1_000, outputTokens,
            asked is null ? null : JsonSerializer.SerializeToElement(new { messages = new[] { new { role = "user", content = asked } } }),
            answered is null ? null : JsonSerializer.SerializeToElement(new { role = "assistant", content = answered }),
            null, null);
        return [root, call];
    }

    private static JsonElement? Json(string? text) => text is null ? null : JsonSerializer.Deserialize<JsonElement>(text);

    private static List<string> Refs(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("sessionRef").GetString()!)];

    private static async Task<JsonElement> ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.ShouldBe(status, text);
            var problem = JsonDocument.Parse(text).RootElement.Clone();
            problem.GetProperty("code").GetString().ShouldBe(code);
            return problem;
        }
    }
}
