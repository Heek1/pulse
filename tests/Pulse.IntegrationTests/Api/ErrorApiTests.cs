using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Errors through the dashboard API (docs/decisions/0055): failures that are the same
/// counted as one, where they started, and whether they are new.
/// </summary>
public sealed class ErrorApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task TheSameFailure_IsOneError_CountedWhereItStarted()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var latest = Failure("ana", Now.AddMinutes(-5), "RateLimitError: retry after 12 s");
        await SeedAsync(projectId,
        [
            .. Failure("ana", Now.AddMinutes(-90), "RateLimitError: retry after 30 s"),
            .. Failure("ben", Now.AddMinutes(-70), "RateLimitError: retry after 5 s", model: "gpt-4.1-mini"),
            .. latest,
            .. Failure(null, Now.AddMinutes(-30), "OrderServiceError: 503 Service Unavailable", SpanKind.Tool, "lookup_order"),
            .. Fine(Now.AddMinutes(-1)),
        ]);

        var list = await octocat.GetJsonAsync($"/v1/projects/{projectId}/errors", Ct);

        // Each trace has two failed spans, the step and the agent it is in: only the step counts.
        var totals = list.GetProperty("totals");
        (Long(totals, "errors"), Long(totals, "groups"), Long(totals, "newGroups"), Long(totals, "traces"), Long(totals, "users"))
            .ShouldBe((4L, 2L, 2L, 4L, 2L));
        list.GetProperty("series").EnumerateArray().Sum(p => Long(p, "errors")).ShouldBe(4);

        var items = list.GetProperty("items").EnumerateArray().ToList();
        items.Count.ShouldBe(2);
        var limited = items[0];
        (Text(limited, "kind"), Text(limited, "name"), Text(limited, "message")).ShouldBe(("llm", "draft_answer", "RateLimitError: retry after 12 s"));
        (Long(limited, "errors"), Long(limited, "traces"), Long(limited, "users")).ShouldBe((3L, 3L, 2L));
        limited.GetProperty("firstSeenAt").GetDateTimeOffset().ShouldBe(Now.AddMinutes(-90).AddMilliseconds(100));
        limited.GetProperty("lastSeenAt").GetDateTimeOffset().ShouldBe(Now.AddMinutes(-5).AddMilliseconds(100));
        limited.GetProperty("isNew").GetBoolean().ShouldBeTrue();
        limited.GetProperty("models").EnumerateArray().Select(m => m.GetString()).ShouldBe(["gpt-4.1", "gpt-4.1-mini"]);
        (limited.GetProperty("trend").GetArrayLength(), limited.GetProperty("trend").EnumerateArray().Sum(n => n.GetInt32())).ShouldBe((24, 3));
        limited.GetProperty("trend").EnumerateArray().TakeLast(2).Select(n => n.GetInt32()).ShouldBe([2, 1]);
        Text(limited.GetProperty("latest"), "traceId").ShouldBe(latest[0].TraceId.ToString("N"));
        Text(limited.GetProperty("latest"), "spanId").ShouldBe("0000000000000002");

        var service = items[1];
        (Text(service, "name"), Long(service, "errors"), Long(service, "users"), service.GetProperty("models").GetArrayLength())
            .ShouldBe(("lookup_order", 1L, 0L, 0));
    }

    [Fact]
    public async Task AnErrorSeenBeforeTheWindow_IsNotNew_AndSaysSince()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var before = Now.AddDays(-3);
        await SeedAsync(projectId, Failure("ana", before, "Timed out after 30 s"), receivedAt: before);
        await SeedAsync(projectId,
        [
            .. Failure("ana", Now.AddHours(-2), "Timed out after 31 s"),
            .. Failure("ana", Now.AddHours(-3), "Timed out after 32 s"),
            .. Failure("ana", Now.AddHours(-1), "Overloaded"),
        ]);

        var list = await octocat.GetJsonAsync($"/v1/projects/{projectId}/errors?sort=newest", Ct);

        Long(list.GetProperty("totals"), "newGroups").ShouldBe(1);
        var items = list.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => (Text(i, "message"), i.GetProperty("isNew").GetBoolean(), Long(i, "errors")))
            .ShouldBe([("Overloaded", true, 1L), ("Timed out after 31 s", false, 2L)]);
        items[1].GetProperty("firstSeenAt").GetDateTimeOffset().ShouldBe(before.AddMilliseconds(100));

        (await Messages(octocat, projectId, "errors?sort=frequent")).ShouldBe(["Timed out after 31 s", "Overloaded"]);
        (await Messages(octocat, projectId, "errors?sort=recent")).ShouldBe(["Overloaded", "Timed out after 31 s"]);
        (await Messages(octocat, projectId, "errors?sort=recent&limit=1")).ShouldBe(["Overloaded"]);
    }

    [Fact]
    public async Task WhenNothingOlderIsKept_NoErrorIsCalledNew()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Failure("ana", Now.AddMinutes(-5), "Overloaded"));

        // The project keeps 30 days.
        var from = Uri.EscapeDataString(Now.AddDays(-30).ToString("O"));
        var list = await octocat.GetJsonAsync($"/v1/projects/{projectId}/errors?from={from}", Ct);

        list.GetProperty("totals").GetProperty("newGroups").ValueKind.ShouldBe(JsonValueKind.Null);
        list.GetProperty("items")[0].GetProperty("isNew").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Filters_KeepTheErrorsOfAKindOrAModel()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId,
        [
            .. Failure("ana", Now.AddMinutes(-3), "Overloaded"),
            .. Failure("ana", Now.AddMinutes(-2), "Overloaded", model: "gpt-4.1-mini", name: "classify"),
            .. Failure("ana", Now.AddMinutes(-1), "No such order", SpanKind.Tool, "lookup_order"),
        ]);

        (await Messages(octocat, projectId, "errors?kind=tool")).ShouldBe(["No such order"]);
        (await Messages(octocat, projectId, "errors?kind=agent")).ShouldBeEmpty();
        (await Messages(octocat, projectId, "errors?model=gpt-4.1-mini")).ShouldBe(["Overloaded"]);

        var empty = await octocat.GetJsonAsync($"/v1/projects/{projectId}/errors?model=none", Ct);
        (Long(empty.GetProperty("totals"), "errors"), empty.GetProperty("series").GetArrayLength()).ShouldBe((0L, 0));
    }

    [Fact]
    public async Task OneError_ListsTheTracesItHappenedIn()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var first = Failure("ana", Now.AddMinutes(-20), "No order 1042");
        var second = Failure("ben", Now.AddMinutes(-10), "No order 7");
        await SeedAsync(projectId, [.. first, .. second, .. Failure("ana", Now.AddMinutes(-5), "Overloaded")]);
        var list = await octocat.GetJsonAsync($"/v1/projects/{projectId}/errors", Ct);
        var id = Text(list.GetProperty("items")[0], "id");

        var detail = await octocat.GetJsonAsync($"/v1/projects/{projectId}/errors/{id}", Ct);

        (Text(detail.GetProperty("error"), "id"), Long(detail.GetProperty("error"), "errors")).ShouldBe((id, 2L));
        detail.GetProperty("series").EnumerateArray().Sum(p => Long(p, "errors")).ShouldBe(2);
        detail.GetProperty("occurrences").EnumerateArray()
            .Select(o => (Text(o, "traceId"), Text(o, "spanId"), Text(o, "message"), Text(o, "model"), Text(o, "traceName"), Text(o, "userRef")))
            .ShouldBe(
            [
                (second[0].TraceId.ToString("N"), "0000000000000002", "No order 7", "gpt-4.1", "answer_ticket", "ben"),
                (first[0].TraceId.ToString("N"), "0000000000000002", "No order 1042", "gpt-4.1", "answer_ticket", "ana"),
            ]);

        // Each trace names the error at the step where it started.
        var trace = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{second[0].TraceId:N}", Ct);
        trace.GetProperty("spans").EnumerateArray().Select(s => Text(s, "errorId")).ShouldBe([null, id]);

        // Not in this window, and not an id at all.
        var from = Uri.EscapeDataString(Now.AddMinutes(-3).ToString("O"));
        await ShouldBeProblemAsync(await octocat.GetAsync($"/v1/projects/{projectId}/errors/{id}?from={from}", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(await octocat.GetAsync($"/v1/projects/{projectId}/errors/nope", Ct), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task AFailureAcrossTheEndOfTheWindow_IsNotCountedTwice()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Failure("ana", Now.AddMinutes(-10), "Overloaded"));

        // The agent starts inside this window, and the call that failed inside it 100 ms later, outside.
        var to = Uri.EscapeDataString(Now.AddMinutes(-10).AddMilliseconds(50).ToString("O"));
        (await Messages(octocat, projectId, $"errors?to={to}")).ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyMembersSeeErrors_AndBadParametersAreRejected()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var stranger = await _host.SignInAsync(2, "stranger", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, Failure("ana", Now.AddMinutes(-1), "Overloaded"));

        await ShouldBeProblemAsync(await stranger.GetAsync($"/v1/projects/{projectId}/errors", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(
            await stranger.GetAsync($"/v1/projects/{projectId}/errors/{Guid.NewGuid():N}", Ct), HttpStatusCode.NotFound, "not_found");

        (string Path, string Field)[] invalid =
        [
            ("errors?sort=loudest", "sort"),
            ("errors?kind=robot", "kind"),
            ("errors?limit=0", "limit"),
            ("errors?model=a%00b", "model"),
            ("errors?interval=2m", "interval"),
            ("errors?from=2026-01-01T00:00:00Z&to=2026-12-01T00:00:00Z", "from"),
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

    /// <summary>A trace whose agent failed because the one step in it did, as the SDKs record an exception on its way up.</summary>
    private static List<IngestSpan> Failure(
        string? user, DateTimeOffset start, string message, SpanKind kind = SpanKind.Llm, string name = "draft_answer", string model = "gpt-4.1")
    {
        var trace = Guid.NewGuid();
        var llm = kind == SpanKind.Llm;
        return
        [
            new IngestSpan(
                trace, 1, null, SpanKind.Agent, "answer_ticket", start, start.AddSeconds(2), SpanStatus.Error, message,
                null, null, null, null, null, null, null, new IngestTrace("answer_ticket", user, null, [], null)),
            new IngestSpan(
                trace, 2, 1, kind, name, start.AddMilliseconds(100), start.AddSeconds(1), SpanStatus.Error, message,
                llm ? "openai" : null, llm ? model : null, null, null, null, null, null, null),
        ];
    }

    private static List<IngestSpan> Fine(DateTimeOffset start) =>
        [
            new IngestSpan(
                Guid.NewGuid(), 1, null, SpanKind.Agent, "answer_ticket", start, start.AddSeconds(2), SpanStatus.Ok, null,
                null, null, null, null, null, null, null, new IngestTrace("answer_ticket", "ana", null, [], null)),
        ];

    private static async Task<List<string?>> Messages(DashboardUser user, Guid projectId, string path) =>
        [.. (await user.GetJsonAsync($"/v1/projects/{projectId}/{path}", Ct)).GetProperty("items").EnumerateArray().Select(i => Text(i, "message"))];

    private static long Long(JsonElement element, string name) => element.GetProperty(name).GetInt64();

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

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
