using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Feedback;
using Pulse.Core.Ingest;
using Pulse.Data.Feedback;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Users through the dashboard API (docs/decisions/0052): the traces that name the same
/// user grouped into one row, and the totals over them.
/// </summary>
public sealed class UserApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task TheList_AddsUpEachUsersTraces_CostliestFirst()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId,
        [
            .. Call("user-42", Now.AddMinutes(-30), session: "chat-1"),
            .. Call("user-42", Now.AddMinutes(-20), session: "chat-1", failed: true),
            .. Call("user-42", Now.AddMinutes(-10), session: "chat-2"),
            .. Call("user-42", Now.AddMinutes(-9)),
            .. Call("user-7", Now.AddMinutes(-5)),
            .. Call(null, Now.AddMinutes(-1), outputTokens: 50_000),
        ]);

        var list = await octocat.GetJsonAsync($"/v1/projects/{projectId}/users", Ct);

        Refs(list).ShouldBe(["user-42", "user-7"]);
        list.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        var user = list.GetProperty("items")[0];
        user.GetProperty("firstSeenAt").GetDateTimeOffset().ShouldBe(Now.AddMinutes(-30));
        user.GetProperty("lastSeenAt").GetDateTimeOffset().ShouldBe(Now.AddMinutes(-9).AddSeconds(3));
        (user.GetProperty("sessions").GetInt64(), user.GetProperty("traces").GetInt64(), user.GetProperty("errorTraces").GetInt64())
            .ShouldBe((2L, 4L, 1L));
        (user.GetProperty("inputTokens").GetInt64(), user.GetProperty("outputTokens").GetInt64()).ShouldBe((4_000L, 2_000L));
        user.GetProperty("costUsd").GetDecimal().ShouldBe(0.024m); // 4 · (1 000 · $2 + 500 · $8) / 10⁶
        (user.GetProperty("ratedUp").GetInt64(), user.GetProperty("ratedDown").GetInt64()).ShouldBe((0L, 0L));
    }

    [Fact]
    public async Task TheList_CountsOnlyTheTracesOfItsWindow_AndCanBeSortedAndNarrowed()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var yesterday = Now.AddHours(-30);
        await SeedAsync(projectId, Call("busy", yesterday), receivedAt: yesterday);
        await SeedAsync(projectId,
        [
            .. Call("busy", Now.AddHours(-4)),
            .. Call("busy", Now.AddHours(-3)),
            .. Call("busy", Now.AddHours(-2), failed: true),
            .. Call("unlucky", Now.AddMinutes(-50), failed: true),
            .. Call("unlucky", Now.AddMinutes(-40), failed: true),
            .. Call("dear", Now.AddMinutes(-30), outputTokens: 5_000),
            .. Call("latest", Now.AddMinutes(-1), outputTokens: 1),
        ]);

        async Task<List<string>> ListAsync(string query) =>
            Refs(await octocat.GetJsonAsync($"/v1/projects/{projectId}/users?{query}", Ct));

        (await ListAsync("sort=costliest")).ShouldBe(["dear", "busy", "unlucky", "latest"]);
        (await ListAsync("sort=busiest&limit=2")).ShouldBe(["busy", "unlucky"]);
        (await ListAsync("sort=failing")).ShouldBe(["unlucky", "busy", "latest", "dear"]); // ties by latest activity
        (await ListAsync("sort=recent")).ShouldBe(["latest", "dear", "unlucky", "busy"]);
        (await ListAsync("status=error")).ShouldBe(["busy", "unlucky"]);
        (await ListAsync("status=ok")).ShouldBe(["dear", "latest"]);
        (await ListAsync("user=dear")).ShouldBe(["dear"]);
        (await ListAsync("user=DEAR")).ShouldBeEmpty();

        var week = await octocat.GetJsonAsync(
            $"/v1/projects/{projectId}/users?user=busy&from={Uri.EscapeDataString(Now.AddDays(-7).ToString("O"))}", Ct);
        week.GetProperty("items")[0].GetProperty("traces").GetInt64().ShouldBe(4);
    }

    [Fact]
    public async Task Pages_CoverEveryUserOnce_EvenWhenTheyWereSeenTogether()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var together = Now.AddMinutes(-10);
        string[] refs = ["a", "B", "Оля", "z 🌧", "b"];
        await SeedAsync(projectId, [.. refs.SelectMany(r => Call(r, together)), .. Call("latest", Now.AddMinutes(-1))]);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await octocat.GetJsonAsync($"/v1/projects/{projectId}/users?sort=recent&limit=2&cursor={cursor}", Ct);
            seen.AddRange(Refs(page));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null && seen.Count < 20);

        seen[0].ShouldBe("latest");
        seen.Count.ShouldBe(6);
        seen.ShouldBe(["latest", .. refs], ignoreOrder: true);
    }

    [Fact]
    public async Task Ratings_CountForTheUserOfTheirTrace()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var liked = Call("user-1", Now.AddMinutes(-10));
        var disliked = Call("user-1", Now.AddMinutes(-9));
        await SeedAsync(projectId, [.. liked, .. disliked, .. Call("user-1", Now.AddMinutes(-8)), .. Call("user-2", Now.AddMinutes(-7))]);
        await RateAsync(projectId, liked[0], FeedbackRating.Up);
        await RateAsync(projectId, disliked[0], FeedbackRating.Down);

        var list = await octocat.GetJsonAsync($"/v1/projects/{projectId}/users?sort=busiest", Ct);

        list.GetProperty("items").EnumerateArray()
            .Select(u => (u.GetProperty("userRef").GetString(), u.GetProperty("ratedUp").GetInt64(), u.GetProperty("ratedDown").GetInt64()))
            .ShouldBe([("user-1", 1L, 1L), ("user-2", 0L, 0L)]);
    }

    [Fact]
    public async Task TheSummary_SaysHowUnevenTheCostIs_AndWhatTheListLeavesOut()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var empty = await octocat.GetJsonAsync($"/v1/projects/{projectId}/users/summary", Ct);
        (empty.GetProperty("users").GetInt64(), empty.GetProperty("topUsers").GetInt64(), empty.GetProperty("costUsd").GetDecimal(),
            empty.GetProperty("topCostUsd").GetDecimal(), empty.GetProperty("unnamedTraces").GetInt64()).ShouldBe((0L, 0L, 0m, 0m, 0L));

        await SeedAsync(projectId,
        [
            .. Enumerable.Range(1, 10).SelectMany(i => Call($"user-{i}", Now.AddMinutes(-i))),
            .. Call("dear", Now.AddMinutes(-20), outputTokens: 5_000, failed: true),
            .. Call(null, Now.AddMinutes(-30)),
            .. Call(null, Now.AddMinutes(-31)),
        ]);

        var all = await octocat.GetJsonAsync($"/v1/projects/{projectId}/users/summary", Ct);
        (all.GetProperty("users").GetInt64(), all.GetProperty("errorUsers").GetInt64(), all.GetProperty("traces").GetInt64())
            .ShouldBe((11L, 1L, 11L));
        all.GetProperty("costUsd").GetDecimal().ShouldBe(0.102m); // 10 · $0.006 + $0.042
        all.GetProperty("topUsers").GetInt64().ShouldBe(2); // a tenth of 11, rounded up
        all.GetProperty("topCostUsd").GetDecimal().ShouldBe(0.048m);
        all.GetProperty("unnamedTraces").GetInt64().ShouldBe(2);
        all.GetProperty("to").GetDateTimeOffset().ShouldBe(Now);

        var failed = await octocat.GetJsonAsync($"/v1/projects/{projectId}/users/summary?status=error", Ct);
        (failed.GetProperty("users").GetInt64(), failed.GetProperty("traces").GetInt64(), failed.GetProperty("unnamedTraces").GetInt64())
            .ShouldBe((1L, 1L, 2L));
    }

    [Fact]
    public async Task UsersOfAnotherProject_AreNotFound()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Call("user-1", Now.AddMinutes(-1)));
        var hubot = await _host.SignInAsync(2, "hubot", Ct);
        var (_, otherProject) = await hubot.PersonalAsync(Ct);

        foreach (var path in (string[])["users", "users/summary", "users?sort=nonsense"])
        {
            await ShouldBeProblemAsync(await hubot.GetAsync($"/v1/projects/{projectId}/{path}", Ct), HttpStatusCode.NotFound, "not_found");
        }

        Refs(await hubot.GetJsonAsync($"/v1/projects/{otherProject}/users", Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task InvalidParameters_AreRejected()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        (string Path, string Field)[] invalid =
        [
            ("users?sort=newest", "sort"),
            ("users?status=failed", "status"),
            ("users?limit=101", "limit"),
            ("users?sort=recent&cursor=nonsense", "cursor"),
            ("users?cursor=AAZhpT5NEMBjaGF0LTE", "cursor"), // a real one, but only recent has pages
            ("users?user=a%00b", "user"),
            ("users/summary?from=2026-01-01T00:00:00Z&to=2026-12-01T00:00:00Z", "from"),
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

    private Task RateAsync(Guid projectId, IngestSpan span, FeedbackRating rating) =>
        _host.WithServicesAsync(services => services.GetRequiredService<FeedbackStore>().SaveAsync(
            projectId, 30, new NewFeedback(span.TraceId, rating, null), Ct));

    /// <summary>One trace of a user: a three-second model call.</summary>
    private static List<IngestSpan> Call(
        string? user, DateTimeOffset start, string? session = null, bool failed = false, int outputTokens = 500) =>
        [
            new IngestSpan(
                Guid.NewGuid(), 1, null, SpanKind.Llm, "final_answer", start, start.AddSeconds(3),
                failed ? SpanStatus.Error : SpanStatus.Ok, failed ? "rate limited" : null,
                "openai", "gpt-4.1", 1_000, outputTokens, null, null, null, new IngestTrace("answer_ticket", user, session, [], null)),
        ];

    private static List<string> Refs(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("userRef").GetString()!)];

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
