using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.Data.Query;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Traces, spans and model metrics through the dashboard API, read from data the
/// worker's writer stored: filters, cursor pages, the span tree, percentiles from
/// merged histograms, and nothing for anyone outside the organisation.
/// </summary>
public sealed class QueryApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task TheList_ShowsTracesWithTheirTotalsAndModels()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        await SeedAsync(projectId, AgentTrace(trace, Now.AddSeconds(-10)));

        var page = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces", Ct);

        page.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        var item = page.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        item.GetProperty("traceId").GetString().ShouldBe(trace.ToString("N"));
        item.GetProperty("name").GetString().ShouldBe("answer_ticket");
        item.GetProperty("status").GetString().ShouldBe("error");
        item.GetProperty("durationMs").GetDouble().ShouldBe(3_000);
        item.GetProperty("userRef").GetString().ShouldBe("user-42");
        item.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ShouldBe(["support"]);
        (item.GetProperty("spanCount").GetInt32(), item.GetProperty("errorCount").GetInt32()).ShouldBe((3, 1));
        (item.GetProperty("inputTokens").GetInt64(), item.GetProperty("outputTokens").GetInt64()).ShouldBe((1_600L, 700L));
        item.GetProperty("costUsd").GetDecimal().ShouldBe(0.0088m);
        item.GetProperty("models").EnumerateArray().Select(m => m.GetString()).ShouldBe(["gpt-4.1-2025-04-14"]);
    }

    [Fact]
    public async Task Pages_FollowTheCursor_NewestFirst_WithoutGapsOrRepeats()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var traces = new List<(Guid Id, DateTimeOffset Start)>();
        for (var i = 1; i <= 7; i++)
        {
            traces.Add((Guid.NewGuid(), Now.AddMinutes(-i)));
        }

        var tie = Now.AddSeconds(-30); // two traces that started in the same microsecond
        traces.Add((Guid.NewGuid(), tie));
        traces.Add((Guid.NewGuid(), tie));
        await SeedAsync(projectId, [.. traces.Select(t => Root(t.Id, t.Start, "step"))]);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var path = $"/v1/projects/{projectId}/traces?limit=4" + (cursor is null ? "" : "&cursor=" + cursor);
            var page = await octocat.GetJsonAsync(path, Ct);
            seen.AddRange(Ids(page));
            cursor = page.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 10);

        // PostgreSQL orders uuids by their bytes, which is the ordinal order of their hex text.
        var expected = traces
            .OrderByDescending(t => t.Start)
            .ThenByDescending(t => t.Id.ToString("N"), StringComparer.Ordinal)
            .Select(t => t.Id.ToString("N"));
        seen.ShouldBe(expected);
        pages.ShouldBe(3);
    }

    [Fact]
    public async Task Filters_NarrowTheList()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var (checkout, search, retry, old) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId,
        [
            Root(checkout, Now.AddMinutes(-1), "checkout_flow", new IngestTrace("checkout_flow", "u-1", "s-1", ["prod", "checkout"], null)),
            Llm(checkout, 2, 1, Now.AddMinutes(-1), 400, "openai", "gpt-4.1"),
            Root(search, Now.AddMinutes(-2), "search", new IngestTrace("search", "u-2", null, ["prod"], null)),
            Llm(search, 2, 1, Now.AddMinutes(-2), 900, "anthropic", "claude-opus-5-5") with { Status = SpanStatus.Error },
            Root(retry, Now.AddMinutes(-3), "Checkout_retry", new IngestTrace("Checkout_retry", null, "s-1", [], null)),
            Root(retry, Now.AddMinutes(-3), "lookup") with { SpanId = 2, ParentSpanId = 1, Kind = SpanKind.Tool, Trace = null },
        ]);
        await SeedAsync(projectId, [Root(old, Now.AddDays(-3), "nightly")], receivedAt: Now.AddDays(-3));

        async Task<List<string>> ListAsync(string query) =>
            Ids(await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces?{query}", Ct));

        var (c, s, r, o) = (checkout.ToString("N"), search.ToString("N"), retry.ToString("N"), old.ToString("N"));
        (await ListAsync("")).ShouldBe([c, s, r]); // the last 24 hours
        (await ListAsync("from=" + Uri.EscapeDataString(Now.AddDays(-4).ToString("O")))).ShouldBe([c, s, r, o]);
        (await ListAsync("status=error")).ShouldBe([s]);
        (await ListAsync("model=gpt-4.1")).ShouldBe([c]);
        (await ListAsync("provider=OpenAI")).ShouldBe([c]);
        (await ListAsync("provider=anthropic&model=gpt-4.1")).ShouldBeEmpty();
        (await ListAsync("tag=prod")).ShouldBe([c, s]);
        (await ListAsync("tag=prod&tag=checkout")).ShouldBe([c]);
        (await ListAsync("user=u-2")).ShouldBe([s]);
        (await ListAsync("session=s-1")).ShouldBe([c, r]);
        (await ListAsync("name=CHECKOUT")).ShouldBe([c, r]);
        (await ListAsync("name=_")).ShouldBe([c, r]); // a literal underscore, not a wildcard
        (await ListAsync("name=%25")).ShouldBeEmpty();
        (await ListAsync("status=&model=")).ShouldBe([c, s, r]); // empty values count as absent
    }

    [Fact]
    public async Task SortedLists_PutTheSlowestOrCostliestFirst_AndThresholdsNarrowThem()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var (quick, slow, pricey) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId,
        [
            Root(quick, Now.AddMinutes(-1), "quick"), // 1 s, $0.00028
            Llm(quick, 2, 1, Now.AddMinutes(-1), 400, "openai", "gpt-4.1"),
            Root(slow, Now.AddMinutes(-2), "slow") with { EndedAt = Now.AddMinutes(-2).AddSeconds(5) }, // 5 s, $0.0028
            Llm(slow, 2, 1, Now.AddMinutes(-2), 400, "openai", "gpt-4.1", 1_000, 100),
            Root(pricey, Now.AddMinutes(-3), "pricey") with { EndedAt = Now.AddMinutes(-3).AddSeconds(2) }, // 2 s, $0.28
            Llm(pricey, 2, 1, Now.AddMinutes(-3), 400, "openai", "gpt-4.1", 100_000, 10_000),
        ]);

        Task<JsonElement> PageAsync(string query) => octocat.GetJsonAsync($"/v1/projects/{projectId}/traces?{query}", Ct);
        async Task<List<string>> ListAsync(string query) => Ids(await PageAsync(query));

        var (q, s, p) = (quick.ToString("N"), slow.ToString("N"), pricey.ToString("N"));
        (await ListAsync("")).ShouldBe([q, s, p]);
        (await ListAsync("sort=newest")).ShouldBe([q, s, p]);
        (await ListAsync("sort=slowest")).ShouldBe([s, p, q]);
        (await ListAsync("sort=costliest")).ShouldBe([p, s, q]);
        (await ListAsync("minDurationMs=2000")).ShouldBe([s, p]);
        (await ListAsync("minDurationMs=2001")).ShouldBe([s]);
        (await ListAsync("minCostUsd=0.0028")).ShouldBe([s, p]);
        (await ListAsync("minCostUsd=0.01&sort=slowest")).ShouldBe([p]);
        (await ListAsync("sort=costliest&minDurationMs=3000")).ShouldBe([s]);

        // A sorted list is the top of its window: one page, no cursor.
        var top = await PageAsync("sort=slowest&limit=1");
        Ids(top).ShouldBe([s]);
        top.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);

        // A newest-first cursor does not carry over to another order.
        var cursor = (await PageAsync("limit=1")).GetProperty("nextCursor").GetString();
        var problem = await ShouldBeProblemAsync(
            await octocat.GetAsync($"/v1/projects/{projectId}/traces?sort=costliest&cursor={cursor}", Ct), HttpStatusCode.BadRequest, "validation_failed");
        problem.GetProperty("errors").TryGetProperty("cursor", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task TheSummary_TotalsTheTracesAFilterMatches()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var (agent, quick, slow) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var lookup = new IngestTrace("lookup", "user-7", null, [], null);
        await SeedAsync(projectId,
        [
            .. AgentTrace(agent, Now.AddSeconds(-10)), // 3 s, failed, user-42, 1600 + 700 tokens, $0.0088
            Root(quick, Now.AddMinutes(-1), "lookup", lookup), // 1 s, $0.00028
            Llm(quick, 2, 1, Now.AddMinutes(-1), 400, "openai", "gpt-4.1"),
            Root(slow, Now.AddMinutes(-2), "lookup", lookup) with { EndedAt = Now.AddMinutes(-2).AddSeconds(6) }, // 6 s, $0.0028
            Llm(slow, 2, 1, Now.AddMinutes(-2), 400, "openai", "gpt-4.1", 1_000, 100),
        ]);

        Task<JsonElement> SummaryAsync(string query) => octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/summary?{query}", Ct);

        var all = await SummaryAsync("");
        (all.GetProperty("traces").GetInt64(), all.GetProperty("errorTraces").GetInt64()).ShouldBe((3L, 1L));
        (all.GetProperty("inputTokens").GetInt64(), all.GetProperty("outputTokens").GetInt64()).ShouldBe((2_700L, 810L));
        all.GetProperty("costUsd").GetDecimal().ShouldBe(0.01188m);
        (all.GetProperty("p50Ms").GetDouble(), all.GetProperty("p95Ms").GetDouble()).ShouldBe((3_000d, 5_700d));
        all.GetProperty("to").GetDateTimeOffset().ShouldBe(Now);
        all.GetProperty("from").GetDateTimeOffset().ShouldBe(Now.AddDays(-1));

        var user = await SummaryAsync("user=user-7");
        (user.GetProperty("traces").GetInt64(), user.GetProperty("errorTraces").GetInt64()).ShouldBe((2L, 0L));
        user.GetProperty("costUsd").GetDecimal().ShouldBe(0.00308m);
        (user.GetProperty("p50Ms").GetDouble(), user.GetProperty("p95Ms").GetDouble()).ShouldBe((3_500d, 5_750d));

        (await SummaryAsync("status=error")).GetProperty("traces").GetInt64().ShouldBe(1);
        (await SummaryAsync("minCostUsd=0.001")).GetProperty("traces").GetInt64().ShouldBe(2);
        (await SummaryAsync("provider=openai&minDurationMs=2000")).GetProperty("traces").GetInt64().ShouldBe(2);

        var none = await SummaryAsync("user=nobody");
        (none.GetProperty("traces").GetInt64(), none.GetProperty("costUsd").GetDecimal()).ShouldBe((0L, 0m));
        none.GetProperty("p50Ms").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task ATrace_HasItsSpanTree_AndSpanContentComesSeparately()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        var start = Now.AddSeconds(-10);
        await SeedAsync(projectId, AgentTrace(trace, start));
        var path = $"/v1/projects/{projectId}/traces/{trace:N}";

        var detail = await octocat.GetJsonAsync(path, Ct);

        detail.GetProperty("trace").GetProperty("traceId").GetString().ShouldBe(trace.ToString("N"));
        detail.GetProperty("metadata").GetProperty("plan").GetString().ShouldBe("pro");
        detail.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        var spans = detail.GetProperty("spans").EnumerateArray().ToList();
        spans.Select(s => (s.GetProperty("spanId").GetString(), s.GetProperty("depth").GetInt32())).ShouldBe(
            [("0000000000000001", 0), ("0000000000000002", 1), ("0000000000000003", 1)]);
        spans[0].GetProperty("kind").GetString().ShouldBe("agent");
        spans[0].GetProperty("parentSpanId").ValueKind.ShouldBe(JsonValueKind.Null);
        spans[2].GetProperty("parentSpanId").GetString().ShouldBe("0000000000000001");
        spans[2].GetProperty("status").GetString().ShouldBe("error");
        spans[2].GetProperty("errorMessage").GetString().ShouldBe("rate limited");
        spans[1].GetProperty("costUsd").GetDecimal().ShouldBe(0.006m); // 1 000 · $2 + 500 · $8 per million
        spans[1].TryGetProperty("input", out _).ShouldBeFalse();

        spans[1].GetProperty("cacheReadTokens").ValueKind.ShouldBe(JsonValueKind.Null);

        var content = await octocat.GetJsonAsync($"{path}/spans/0000000000000002", Ct);
        content.GetProperty("input").GetProperty("messages")[0].GetProperty("content").GetString().ShouldBe("Where is my order?");
        content.GetProperty("output").GetProperty("content").GetString().ShouldBe("It ships tomorrow.");
        content.GetProperty("attributes").GetProperty("temperature").GetDouble().ShouldBe(0.2);
        (await octocat.GetJsonAsync($"{path}/spans/0000000000000001", Ct)).GetProperty("input").ValueKind.ShouldBe(JsonValueKind.Null);

        // `at` (the start a list returns) narrows the search to the days around it.
        var at = Uri.EscapeDataString(start.ToString("O"));
        (await octocat.GetJsonAsync($"{path}?at={at}", Ct)).GetProperty("spans").GetArrayLength().ShouldBe(3);
        var tenDaysEarlier = Uri.EscapeDataString(start.AddDays(-10).ToString("O"));
        await ShouldBeProblemAsync(await octocat.GetAsync($"{path}?at={tenDaysEarlier}", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(await octocat.GetAsync($"{path}/spans/00000000000000ff", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(await octocat.GetAsync($"/v1/projects/{projectId}/traces/{Guid.NewGuid():N}", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(await octocat.GetAsync($"/v1/projects/{projectId}/traces/not-a-trace-id", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(await octocat.GetAsync($"{path}/spans/xyz", Ct), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task ASpanTheGuardTouched_SaysWhatBudgetGuardDid()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        var start = Now.AddSeconds(-10);
        using var downgraded = JsonDocument.Parse(
            """{"pulse.guard.action":"downgrade","pulse.guard.reason":"exceeded","pulse.guard.period":"day","pulse.guard.requested_model":"gpt-4.1","temperature":0.2}""");
        using var warned = JsonDocument.Parse("""{"pulse.guard.action":"warn","pulse.guard.reason":"exceeded","pulse.guard.period":"week"}""");
        using var unknown = JsonDocument.Parse("""{"pulse.guard.action":"throttle"}""");
        await SeedAsync(projectId,
        [
            Root(trace, start, "answer_ticket"),
            Llm(trace, 2, 1, start.AddMilliseconds(10), 400, "openai", "gpt-5-mini") with { Attributes = downgraded.RootElement.Clone() },
            Llm(trace, 3, 1, start.AddMilliseconds(500), 200, "anthropic", "claude-haiku-5-5") with { Attributes = warned.RootElement.Clone() },
            Llm(trace, 4, 1, start.AddMilliseconds(800), 100, "openai", "gpt-5-nano") with { Attributes = unknown.RootElement.Clone() },
        ]);

        var spans = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{trace:N}", Ct)).GetProperty("spans");

        spans[0].GetProperty("guard").ValueKind.ShouldBe(JsonValueKind.Null);
        var downgrade = spans[1].GetProperty("guard");
        (downgrade.GetProperty("action").GetString(), downgrade.GetProperty("reason").GetString(), downgrade.GetProperty("period").GetString())
            .ShouldBe(("downgrade", "exceeded", "day"));
        downgrade.GetProperty("requestedModel").GetString().ShouldBe("gpt-4.1");
        spans[1].GetProperty("model").GetString().ShouldBe("gpt-5-mini");
        var warn = spans[2].GetProperty("guard");
        warn.GetProperty("action").GetString().ShouldBe("warn");
        warn.GetProperty("period").ValueKind.ShouldBe(JsonValueKind.Null);
        spans[3].GetProperty("guard").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task AHugeTrace_IsCutOffAtTheSpanLimit()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        var start = Now.AddMinutes(-5);
        var spans = Enumerable.Range(2, TraceReader.MaxSpans)
            .Select(i => Root(trace, start.AddMilliseconds(i), "tool") with
            {
                SpanId = i,
                ParentSpanId = 1,
                Kind = SpanKind.Tool,
                Trace = null,
            })
            .Prepend(Root(trace, start, "agent"))
            .ToList();
        await SeedAsync(projectId, spans);

        var detail = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{trace:N}", Ct);

        detail.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        detail.GetProperty("spans").GetArrayLength().ShouldBe(TraceReader.MaxSpans);
        detail.GetProperty("trace").GetProperty("spanCount").GetInt32().ShouldBe(TraceReader.MaxSpans + 1);
    }

    [Fact]
    public async Task ATraceStoredOnTwoDays_IsShownAsOne()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        await SeedAsync(projectId, AgentTrace(trace, Now.AddSeconds(-10)));

        // A span that comes back more than two days after the first gets a row on a later storage day.
        await _host.WithServicesAsync(async services =>
        {
            await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
                """
                INSERT INTO traces (project_id, retention_days, day, trace_id, started_at, ended_at, status, tags, span_count, total_cost_usd)
                VALUES (@project, 30, @day, @trace, @started, @ended, 0, '{late}', 1, 0.5);
                INSERT INTO spans (project_id, retention_days, day, trace_id, span_id, parent_span_id, kind, name, started_at, ended_at,
                                   duration_ms, status)
                VALUES (@project, 30, @day, @trace, 4, 1, 1, 'callback', @started, @ended, 1000, 0);
                """);
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("day", DateOnly.FromDateTime(Now.UtcDateTime).AddDays(1));
            command.Parameters.AddWithValue("trace", trace);
            command.Parameters.AddWithValue("started", Now.AddSeconds(-5).UtcDateTime);
            command.Parameters.AddWithValue("ended", Now.AddSeconds(-4).UtcDateTime);
            await command.ExecuteNonQueryAsync(Ct);
        });

        var detail = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{trace:N}", Ct);

        var summary = detail.GetProperty("trace");
        summary.GetProperty("spanCount").GetInt32().ShouldBe(4);
        summary.GetProperty("costUsd").GetDecimal().ShouldBe(0.5088m);
        summary.GetProperty("name").GetString().ShouldBe("answer_ticket");
        summary.GetProperty("status").GetString().ShouldBe("error");
        summary.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ShouldBe(["late", "support"]);
        detail.GetProperty("spans").EnumerateArray().Select(s => s.GetProperty("depth").GetInt32()).ShouldBe([0, 1, 1, 1]);
    }

    [Fact]
    public async Task ModelMetrics_ShowCostCallsAndPercentilesPerModel()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var hour = Now.AddHours(-1); // 11:00
        var spans = new List<IngestSpan>();
        for (var i = 1; i <= 10; i++)
        {
            // gpt-4.1: 100 … 1000 ms, five calls in 11:00–11:15 and five in 11:30–11:45; one fails.
            var at = hour.AddMinutes(i <= 5 ? 10 : 40);
            spans.Add(Llm(Guid.NewGuid(), 1, null, at, i * 100, "openai", "gpt-4.1", 1_000, 100) with
            {
                Status = i == 3 ? SpanStatus.Error : SpanStatus.Ok,
            });
        }

        for (var i = 0; i < 4; i++)
        {
            spans.Add(Llm(Guid.NewGuid(), 1, null, hour.AddMinutes(41), 2_000, "anthropic", "claude-opus-5-5", 1_000, 1_000));
        }

        spans.Add(Llm(Guid.NewGuid(), 1, null, Now.AddHours(-3), 50, "openai", "gpt-4.1", 1, 1)); // outside the window
        await SeedAsync(projectId, spans);

        var from = Uri.EscapeDataString(hour.ToString("O"));
        var to = Uri.EscapeDataString(Now.ToString("O"));
        var metrics = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/models?from={from}&to={to}&interval=15m", Ct);

        metrics.GetProperty("interval").GetString().ShouldBe("15m");
        var totals = metrics.GetProperty("totals");
        (totals.GetProperty("calls").GetInt64(), totals.GetProperty("errors").GetInt64()).ShouldBe((14L, 1L));
        (totals.GetProperty("inputTokens").GetInt64(), totals.GetProperty("outputTokens").GetInt64()).ShouldBe((14_000L, 5_000L));
        // gpt-4.1: 10 · (1 000 · $2 + 100 · $8) / 10⁶ = $0.028; claude-opus-5-5: 4 · (1 000 · $4 + 1 000 · $20) / 10⁶ = $0.096.
        totals.GetProperty("costUsd").GetDecimal().ShouldBe(0.124m);
        totals.GetProperty("avgMs").GetDouble().ShouldBe((5_500 + 8_000) / 14.0, tolerance: 0.01);

        metrics.GetProperty("series").EnumerateArray()
            .Select(p => (p.GetProperty("at").GetDateTimeOffset(), p.GetProperty("stats").GetProperty("calls").GetInt64()))
            .ShouldBe([(hour, 5L), (hour.AddMinutes(30), 9L)]);

        var models = metrics.GetProperty("models").EnumerateArray().ToList();
        models.Select(m => m.GetProperty("model").GetString()).ShouldBe(["claude-opus-5-5", "gpt-4.1"]); // costliest first
        var claude = models[0].GetProperty("totals");
        claude.GetProperty("p50Ms").GetDouble().ShouldBeInRange(2_000 / 1.1, 2_000 * 1.1);
        var gpt = models[1].GetProperty("totals");
        gpt.GetProperty("p50Ms").GetDouble().ShouldBeInRange(500 / 1.1, 500 * 1.1);
        gpt.GetProperty("p95Ms").GetDouble().ShouldBeInRange(1_000 / 1.1, 1_000 * 1.1);
        gpt.GetProperty("errors").GetInt64().ShouldBe(1);
        models[1].GetProperty("series").EnumerateArray()
            .Select(p => p.GetProperty("stats").GetProperty("calls").GetInt64())
            .ShouldBe([5L, 5L]);
        models[0].GetProperty("series").GetArrayLength().ShouldBe(1);

        // The defaults: the last 24 hours in 15-minute buckets, the earlier call included.
        var day = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/models", Ct);
        day.GetProperty("interval").GetString().ShouldBe("15m");
        day.GetProperty("totals").GetProperty("calls").GetInt64().ShouldBe(15);
    }

    [Fact]
    public async Task ModelMetrics_OfAQuietProject_AreEmpty()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var metrics = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/models", Ct);

        metrics.GetProperty("totals").GetProperty("calls").GetInt64().ShouldBe(0);
        metrics.GetProperty("totals").GetProperty("p50Ms").ValueKind.ShouldBe(JsonValueKind.Null);
        metrics.GetProperty("series").GetArrayLength().ShouldBe(0);
        metrics.GetProperty("models").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task PrivacyMetrics_CountWhatTheSdkMasked_ByKindHourAndSpanName()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var ten = Now.AddHours(-2); // 10:00, a whole hour
        await SeedAsync(projectId,
        [
            Masked(ten.AddMinutes(5), "answer_ticket", """{"pulse.privacy.email": 2, "pulse.privacy.card": 1, "temperature": 0.2}"""),
            Masked(ten.AddMinutes(50), "answer_ticket", """{"pulse.privacy.email": 1, "pulse.privacy.Bogus": 7}"""),
            Masked(ten.AddHours(1).AddMinutes(1), "refund", """{"pulse.privacy.phone": 4, "pulse.privacy.redact_failed": 1}"""),
            Masked(Now.AddDays(-8), "answer_ticket", """{"pulse.privacy.email": 100}"""), // before the default week
            Llm(Guid.NewGuid(), 1, null, ten.AddMinutes(7), 100, "openai", "gpt-4.1"),
        ]);

        var week = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/privacy", Ct);

        week.GetProperty("interval").GetString().ShouldBe("1h");
        (week.GetProperty("to").GetDateTimeOffset() - week.GetProperty("from").GetDateTimeOffset()).ShouldBe(TimeSpan.FromDays(7));
        week.GetProperty("masked").GetInt64().ShouldBe(9);
        week.GetProperty("kinds").EnumerateArray()
            .Select(k => (k.GetProperty("kind").GetString(), k.GetProperty("masked").GetInt64(), k.GetProperty("spans").GetInt64()))
            .ShouldBe([("phone", 4L, 1L), ("email", 3L, 2L), ("card", 1L, 1L), ("redact_failed", 1L, 1L)]);
        week.GetProperty("series").EnumerateArray()
            .Select(p => (p.GetProperty("at").GetDateTimeOffset(), p.GetProperty("masked").GetInt64(), Counts(p.GetProperty("kinds"))))
            .ShouldBe([(ten, 4L, "card=1,email=3"), (ten.AddHours(1), 5L, "phone=4,redact_failed=1")]);
        week.GetProperty("spanNames").EnumerateArray()
            .Select(n => (n.GetProperty("name").GetString(), n.GetProperty("masked").GetInt64(), Counts(n.GetProperty("kinds"))))
            .ShouldBe([("refund", 5L, "phone=4,redact_failed=1"), ("answer_ticket", 4L, "card=1,email=3")]);

        var from = Uri.EscapeDataString(Now.AddDays(-30).ToString("O"));
        var month = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/privacy?from={from}&interval=1d", Ct);
        month.GetProperty("masked").GetInt64().ShouldBe(109);
        month.GetProperty("series").EnumerateArray().Select(p => p.GetProperty("masked").GetInt64()).ShouldBe([100L, 9L]);

        static string Counts(JsonElement kinds) =>
            string.Join(',', kinds.EnumerateObject().Select(k => $"{k.Name}={k.Value.GetInt64()}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task PrivacyMetrics_OfAQuietProject_AreEmpty()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var privacy = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/privacy", Ct);

        privacy.GetProperty("masked").GetInt64().ShouldBe(0);
        privacy.GetProperty("kinds").GetArrayLength().ShouldBe(0);
        privacy.GetProperty("series").GetArrayLength().ShouldBe(0);
        privacy.GetProperty("spanNames").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Outsiders_SeeNothing_AndMembersRead()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        await SeedAsync(projectId, AgentTrace(trace, Now.AddSeconds(-10)));
        var hubot = await _host.SignInAsync(2, "hubot", Ct);
        var (_, hubotProject) = await hubot.PersonalAsync(Ct);

        string[] paths =
        [
            $"/v1/projects/{projectId}/traces",
            $"/v1/projects/{projectId}/traces?status=bogus",
            $"/v1/projects/{projectId}/traces/summary",
            $"/v1/projects/{projectId}/traces/summary?minCostUsd=bogus",
            $"/v1/projects/{projectId}/traces/{trace:N}",
            $"/v1/projects/{projectId}/traces/{trace:N}/spans/0000000000000002",
            $"/v1/projects/{projectId}/metrics/models",
            $"/v1/projects/{projectId}/metrics/models?interval=bogus",
            $"/v1/projects/{projectId}/metrics/privacy",
            $"/v1/projects/{projectId}/metrics/privacy?interval=1m",
            $"/v1/projects/{Guid.NewGuid()}/traces",
        ];
        foreach (var path in paths)
        {
            await ShouldBeProblemAsync(await hubot.GetAsync(path, Ct), HttpStatusCode.NotFound, "not_found");
        }

        // A project of hubot's own in the path never reaches octocat's trace.
        await ShouldBeProblemAsync(await hubot.GetAsync($"/v1/projects/{hubotProject}/traces/{trace:N}", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(
            await hubot.GetAsync($"/v1/projects/{hubotProject}/traces/{trace:N}/spans/0000000000000002", Ct), HttpStatusCode.NotFound, "not_found");
        Ids(await hubot.GetJsonAsync($"/v1/projects/{hubotProject}/traces", Ct)).ShouldBeEmpty();
        (await hubot.GetJsonAsync($"/v1/projects/{hubotProject}/metrics/models", Ct)).GetProperty("models").GetArrayLength().ShouldBe(0);

        // Once a member, hubot reads octocat's traces.
        await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "hubot" }, HttpStatusCode.Created, Ct);
        Ids(await hubot.GetJsonAsync($"/v1/projects/{projectId}/traces", Ct)).ShouldBe([trace.ToString("N")]);
        (await hubot.GetJsonAsync($"/v1/projects/{projectId}/traces/{trace:N}", Ct)).GetProperty("spans").GetArrayLength().ShouldBe(3);

        using var anonymous = await _host.Browser().GetAsync($"/v1/projects/{projectId}/traces", Ct);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("traces?status=maybe", "status")]
    [InlineData("traces?status=ok&status=error", "status")]
    [InlineData("traces?limit=0", "limit")]
    [InlineData("traces?limit=101", "limit")]
    [InlineData("traces?limit=ten", "limit")]
    [InlineData("traces?limit=-5", "limit")]
    [InlineData("traces?cursor=bogus", "cursor")]
    [InlineData("traces?cursor=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAA%21%21", "cursor")]
    [InlineData("traces?from=yesterday", "from")]
    [InlineData("traces?from=1999-12-31T00:00:00Z", "from")]
    [InlineData("traces?from=2026-12-02T12:00:00Z&to=2026-12-01T12:00:00Z", "to")]
    [InlineData("traces?from=2026-12-03T00:00:00Z", "to")]
    [InlineData("traces?from=2026-01-01T00:00:00Z&to=2026-12-01T00:00:00Z", "from")]
    [InlineData("traces?user=a%01b", "user")]
    [InlineData("traces?tag=1&tag=2&tag=3&tag=4&tag=5&tag=6&tag=7&tag=8&tag=9&tag=10&tag=11", "tag")]
    [InlineData("traces?sort=random", "sort")]
    [InlineData("traces?sort=slowest&sort=newest", "sort")]
    [InlineData("traces?minDurationMs=-1", "minDurationMs")]
    [InlineData("traces?minDurationMs=1.5", "minDurationMs")]
    [InlineData("traces?minDurationMs=7948800001", "minDurationMs")]
    [InlineData("traces?minCostUsd=-0.1", "minCostUsd")]
    [InlineData("traces?minCostUsd=1e3", "minCostUsd")]
    [InlineData("traces?minCostUsd=1000000.01", "minCostUsd")]
    [InlineData("traces/summary?status=maybe", "status")]
    [InlineData("traces/summary?minDurationMs=soon", "minDurationMs")]
    [InlineData("traces/summary?from=2026-01-01T00:00:00Z&to=2026-12-01T00:00:00Z", "from")]
    [InlineData("traces/4bf92f3577b34da6a3ce929d0e0e4736?at=soon", "at")]
    [InlineData("metrics/models?interval=2m", "interval")]
    [InlineData("metrics/models?interval=1m&from=2026-11-01T00:00:00Z", "interval")]
    [InlineData("metrics/models?to=2026-11-01T00:00:00Z&from=2026-12-01T00:00:00Z", "to")]
    [InlineData("metrics/privacy?interval=15m", "interval")]
    [InlineData("metrics/privacy?interval=2h", "interval")]
    [InlineData("metrics/privacy?interval=1h&from=2026-11-01T00:00:00Z", "interval")]
    [InlineData("metrics/privacy?from=2026-01-01T00:00:00Z", "from")]
    public async Task InvalidParameters_AreRejected(string path, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await ShouldBeProblemAsync(
            await octocat.GetAsync($"/v1/projects/{projectId}/{path}", Ct), HttpStatusCode.BadRequest, "validation_failed");

        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task CachedCalls_ShowWhatThePromptCacheReadAndSaved_InTheTraceAndTheModelMetrics()
    {
        _host.Time.Advance(TimeSpan.FromDays(10)); // 2026-12-12: gpt-4.1 has a cached-input price ($0.50) from 2026-12-11
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        var spans = AgentTrace(trace, Now.AddSeconds(-10));
        using var cache = JsonDocument.Parse("""{"gen_ai.usage.cache_read.input_tokens": 800}""");
        spans[1] = spans[1] with { Attributes = cache.RootElement.Clone() };
        await SeedAsync(projectId, spans);

        var detail = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{trace:N}", Ct);

        // 200 plain input × $2 + 800 read × $0.50 + 500 output × $8 = $0.0048; all input at $2 would cost $0.0012 more.
        var call = detail.GetProperty("spans")[1];
        (call.GetProperty("cacheReadTokens").GetInt32(), call.GetProperty("cacheWriteTokens").GetInt32()).ShouldBe((800, 0));
        (call.GetProperty("cacheSavedUsd").GetDecimal(), call.GetProperty("costUsd").GetDecimal()).ShouldBe((0.0012m, 0.0048m));
        detail.GetProperty("spans")[2].GetProperty("cacheSavedUsd").ValueKind.ShouldBe(JsonValueKind.Null);

        var totals = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/models", Ct)).GetProperty("totals");
        (totals.GetProperty("cacheReadTokens").GetInt64(), totals.GetProperty("cacheWriteTokens").GetInt64()).ShouldBe((800L, 0L));
        totals.GetProperty("cacheSavedUsd").GetDecimal().ShouldBe(0.0012m);
    }

    [Fact]
    public async Task StreamedCalls_ShowTheirFirstToken_InTheTraceAndTheModelMetrics()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        var spans = AgentTrace(trace, Now.AddSeconds(-10));
        using var streamed = JsonDocument.Parse("""{"gen_ai.response.time_to_first_chunk": 0.3}""");
        spans[1] = spans[1] with { Attributes = streamed.RootElement.Clone() };
        await SeedAsync(projectId, spans);

        var detail = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{trace:N}", Ct);
        detail.GetProperty("spans")[1].GetProperty("firstTokenMs").GetDouble().ShouldBe(300);
        detail.GetProperty("spans")[2].GetProperty("firstTokenMs").ValueKind.ShouldBe(JsonValueKind.Null);

        var metrics = await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/models", Ct);
        var totals = metrics.GetProperty("totals");
        totals.GetProperty("streamedCalls").GetInt64().ShouldBe(1);
        // From a histogram, so within about 9 %.
        totals.GetProperty("firstTokenP50Ms").GetDouble().ShouldBe(300, tolerance: 27);
        totals.GetProperty("firstTokenP95Ms").GetDouble().ShouldBe(300, tolerance: 27);
        metrics.GetProperty("series")[0].GetProperty("stats").GetProperty("streamedCalls").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task WithoutStreaming_TheModelMetricsHaveNoFirstToken()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, AgentTrace(Guid.NewGuid(), Now.AddSeconds(-10)));

        var totals = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/metrics/models", Ct)).GetProperty("totals");

        totals.GetProperty("streamedCalls").GetInt64().ShouldBe(0);
        totals.GetProperty("firstTokenP50Ms").ValueKind.ShouldBe(JsonValueKind.Null);
        totals.GetProperty("firstTokenP95Ms").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans, DateTimeOffset? receivedAt = null) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), receivedAt ?? Now, spans)], Ct));

    private static IngestSpan Root(Guid trace, DateTimeOffset start, string name, IngestTrace? info = null) =>
        new(trace, 1, null, SpanKind.Agent, name, start, start.AddSeconds(1), SpanStatus.Ok, null,
            null, null, null, null, null, null, null, info ?? new IngestTrace(name, null, null, [], null));

    private static IngestSpan Llm(
        Guid trace, long spanId, long? parent, DateTimeOffset start, double milliseconds, string provider, string model,
        int inputTokens = 100, int outputTokens = 10) =>
        new(trace, spanId, parent, SpanKind.Llm, "chat", start, start.AddMilliseconds(milliseconds), SpanStatus.Ok, null,
            provider, model, inputTokens, outputTokens, null, null, null, null);

    /// <summary>A span whose attributes carry what the SDK's Privacy Shield masked in it.</summary>
    private static IngestSpan Masked(DateTimeOffset start, string name, string attributes)
    {
        using var json = JsonDocument.Parse(attributes);
        return new IngestSpan(
            Guid.NewGuid(), 1, null, SpanKind.Chain, name, start, start.AddMilliseconds(20), SpanStatus.Ok, null,
            null, null, null, null, null, null, json.RootElement.Clone(), null);
    }

    /// <summary>An agent step with two model calls, one of which failed (as in the writer's tests).</summary>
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
            trace, 2, 1, SpanKind.Llm, "chat.completions", start.AddMilliseconds(100), start.AddMilliseconds(1_300), SpanStatus.Ok, null,
            "openai", "gpt-4.1-2025-04-14", 1_000, 500,
            input.RootElement.Clone(), output.RootElement.Clone(), attributes.RootElement.Clone(), null);
        var retry = call with
        {
            SpanId = 3,
            StartedAt = start.AddMilliseconds(1_400),
            EndedAt = start.AddMilliseconds(2_000),
            Status = SpanStatus.Error,
            ErrorMessage = "rate limited",
            InputTokens = 600,
            OutputTokens = 200,
        };
        return [root, call, retry];
    }

    private static List<string> Ids(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("traceId").GetString()!)];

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
