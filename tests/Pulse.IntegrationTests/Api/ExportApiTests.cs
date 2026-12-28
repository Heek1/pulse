using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Core.Query;
using Pulse.Data.Ingest;
using Pulse.Data.Query;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>Exports of traces as JSON Lines (docs/decisions/0031).</summary>
public sealed class ExportApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task AnExport_IsOneTracePerLine_OldestFirst_WithSpansAndContent()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var (older, newer) = (Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId, [.. AgentTrace(newer, Now.AddMinutes(-1)), .. AgentTrace(older, Now.AddMinutes(-5))]);

        using var response = await ExportAsync(octocat, $"/v1/projects/{projectId}/export");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/x-ndjson");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        response.Content.Headers.ContentDisposition.FileName!.Trim('"').ShouldEndWith(".jsonl");
        var text = await response.Content.ReadAsStringAsync(Ct);
        text.ShouldEndWith("\n");
        var lines = Lines(text);
        lines.Select(l => l.GetProperty("traceId").GetString()).ShouldBe([older.ToString("N"), newer.ToString("N")]);

        var trace = lines[0];
        trace.GetProperty("name").GetString().ShouldBe("answer_ticket");
        trace.GetProperty("status").GetString().ShouldBe("error");
        trace.GetProperty("userRef").GetString().ShouldBe("user-42");
        trace.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ShouldBe(["support"]);
        trace.GetProperty("metadata").GetProperty("plan").GetString().ShouldBe("pro");
        trace.GetProperty("spanCount").GetInt32().ShouldBe(2);
        trace.GetProperty("costUsd").GetDecimal().ShouldBeGreaterThan(0);
        var spans = trace.GetProperty("spans").EnumerateArray().ToList();
        spans.Select(s => s.GetProperty("spanId").GetString()).ShouldBe(["0000000000000001", "0000000000000002"]);
        var call = spans[1];
        call.GetProperty("parentSpanId").GetString().ShouldBe("0000000000000001");
        call.GetProperty("kind").GetString().ShouldBe("llm");
        call.GetProperty("status").GetString().ShouldBe("error");
        call.GetProperty("errorMessage").GetString().ShouldBe("rate limited");
        call.GetProperty("model").GetString().ShouldBe("gpt-4.1-2025-04-14");
        call.GetProperty("inputTokens").GetInt32().ShouldBe(1_000);
        call.GetProperty("costUsd").GetDecimal().ShouldBeGreaterThan(0);
        call.GetProperty("cacheReadTokens").ValueKind.ShouldBe(JsonValueKind.Null); // it did not use the prompt cache
        call.GetProperty("cacheSavedUsd").ValueKind.ShouldBe(JsonValueKind.Null);
        call.GetProperty("firstTokenMs").ValueKind.ShouldBe(JsonValueKind.Null);
        call.GetProperty("input").GetProperty("messages")[0].GetProperty("content").GetString().ShouldBe("Where is my order?");
        call.GetProperty("output").GetProperty("content").GetString().ShouldBe("It ships tomorrow.");
        call.GetProperty("attributes").GetProperty("temperature").GetDouble().ShouldBe(0.2);

        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit", Ct))
            .GetProperty("items").EnumerateArray().First();
        entry.GetProperty("action").GetString().ShouldBe("data.exported");
        entry.GetProperty("projectId").GetGuid().ShouldBe(projectId);
        var details = entry.GetProperty("details");
        details.GetProperty("content").GetString().ShouldBe("true");
        details.TryGetProperty("filters", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ContentFalse_LeavesOutPromptsAndOutputs_AndFiltersApply()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var (failed, fine) = (Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId, [.. AgentTrace(failed, Now.AddMinutes(-2)), Root(fine, Now.AddMinutes(-1), "health_check")]);

        using var response = await ExportAsync(octocat, $"/v1/projects/{projectId}/export?status=error&content=false");

        var line = Lines(await response.Content.ReadAsStringAsync(Ct)).ShouldHaveSingleItem();
        line.GetProperty("traceId").GetString().ShouldBe(failed.ToString("N"));
        foreach (var span in line.GetProperty("spans").EnumerateArray())
        {
            span.TryGetProperty("input", out _).ShouldBeFalse();
            span.TryGetProperty("output", out _).ShouldBeFalse();
        }

        var details = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit", Ct))
            .GetProperty("items")[0].GetProperty("details");
        details.GetProperty("content").GetString().ShouldBe("false");
        details.GetProperty("filters").GetString().ShouldBe("status=error");
    }

    [Fact]
    public async Task AnEmptyWindow_IsAnEmptyFile()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        using var response = await ExportAsync(octocat, $"/v1/projects/{projectId}/export");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnExportOfOnePromptVersion_IsAuditedWithIt()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);

        using var response = await ExportAsync(octocat, $"/v1/projects/{projectId}/export?prompt=answer_ticket&promptVersion=4");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var details = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit", Ct))
            .GetProperty("items")[0].GetProperty("details");
        details.GetProperty("filters").GetString().ShouldBe("prompt=answer_ticket; promptVersion=4");
    }

    [Fact]
    public async Task ALongExport_StopsAtTheLimit_AndSaysWhereToContinue()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var traces = Enumerable.Range(1, 5).Select(i => (Id: Guid.NewGuid(), Start: Now.AddMinutes(-i))).ToList();
        await SeedAsync(projectId, [.. traces.Select(t => Root(t.Id, t.Start, "step"))]);
        var filter = new TraceFilter { Window = new TimeWindow(Now.AddHours(-1), Now) };

        var seen = new List<string>();
        TraceCursor? after = null;
        var rounds = 0;
        await _host.WithServicesAsync(async services =>
        {
            var exporter = services.GetRequiredService<TraceExporter>();
            do
            {
                using var output = new MemoryStream();
                var result = await exporter.WriteAsync(projectId, filter, after, content: false, output, maxTraces: 2, Ct);
                var lines = Lines(Encoding.UTF8.GetString(output.ToArray()));
                if (result.Next is { } next)
                {
                    lines[^1].GetProperty("next").GetString().ShouldBe(next.Encode());
                    lines.RemoveAt(lines.Count - 1);
                }

                lines.Count.ShouldBe(result.Traces);
                seen.AddRange(lines.Select(l => l.GetProperty("traceId").GetString()!));
                after = result.Next;
                rounds++;
            }
            while (after is not null && rounds < 10);
        });

        seen.ShouldBe(traces.OrderBy(t => t.Start).Select(t => t.Id.ToString("N")));
        rounds.ShouldBe(3);
    }

    [Fact]
    public async Task OnlyMembers_FromTheDashboard_MayExport_AFewTimesAMinute()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/export";

        using (var stranger = await ExportAsync(mona, path))
        {
            stranger.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        using (var crossSite = await ExportAsync(octocat, path, "cross-site"))
        {
            crossSite.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await crossSite.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("export_cross_site");
        }

        using (var invalid = await ExportAsync(octocat, path + "?content=maybe"))
        {
            invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        for (var i = 0; i < 3; i++)
        {
            using var allowed = await ExportAsync(octocat, path);
            allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var limited = await ExportAsync(octocat, path);
        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.ShouldNotBeNull();
    }

    private static Task<HttpResponseMessage> ExportAsync(DashboardUser user, string path, string fetchSite = "same-origin") =>
        user.Browser.SendAsync(HttpMethod.Get, path, request => request.Headers.Add("Sec-Fetch-Site", fetchSite), Ct);

    private static List<JsonElement> Lines(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement.Clone())];

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), Now, spans)], Ct));

    private static IngestSpan Root(Guid trace, DateTimeOffset start, string name) =>
        new(trace, 1, null, SpanKind.Agent, name, start, start.AddSeconds(1), SpanStatus.Ok, null,
            null, null, null, null, null, null, null, new IngestTrace(name, null, null, [], null));

    /// <summary>An agent step and a failed model call with content.</summary>
    private static List<IngestSpan> AgentTrace(Guid trace, DateTimeOffset start)
    {
        using var metadata = JsonDocument.Parse("""{"plan":"pro"}""");
        using var input = JsonDocument.Parse("""{"messages":[{"role":"user","content":"Where is my order?"}]}""");
        using var output = JsonDocument.Parse("""{"content":"It ships tomorrow."}""");
        using var attributes = JsonDocument.Parse("""{"temperature":0.2}""");
        var root = new IngestSpan(
            trace, 1, null, SpanKind.Agent, "answer_ticket", start, start.AddSeconds(3), SpanStatus.Ok, null,
            null, null, null, null, null, null, null,
            new IngestTrace("answer_ticket", "user-42", null, ["support"], metadata.RootElement.Clone()));
        var call = new IngestSpan(
            trace, 2, 1, SpanKind.Llm, "chat.completions", start.AddMilliseconds(100), start.AddMilliseconds(1_300), SpanStatus.Error,
            "rate limited", "openai", "gpt-4.1-2025-04-14", 1_000, 500,
            input.RootElement.Clone(), output.RootElement.Clone(), attributes.RootElement.Clone(), null);
        return [root, call];
    }
}
