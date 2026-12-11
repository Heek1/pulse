using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// The Model Swap Simulator and the price list through the dashboard API: recorded
/// calls re-priced at the seeded price of another model, per day, feature, user and
/// model, with unpriced calls set aside, and nothing for anyone outside the organisation.
/// </summary>
public sealed class ModelSwapApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task Prices_ListEveryModelWithItsPrice_ForSignedInUsers()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);

        var prices = await octocat.GetJsonAsync("/v1/prices", Ct);

        var models = prices.GetProperty("models").EnumerateArray().ToList();
        models.Count.ShouldBeGreaterThan(20);
        var mini = models.Single(m => m.GetProperty("model").GetString() == "gpt-4.1-mini");
        mini.GetProperty("provider").GetString().ShouldBe("openai");
        (mini.GetProperty("inputPerMTok").GetDecimal(), mini.GetProperty("outputPerMTok").GetDecimal()).ShouldBe((0.4m, 1.6m));

        using var anonymous = await _host.Browser().GetAsync("/v1/prices", Ct);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Prices_IncludeCachePrices_FromTheDayTheyApply()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        Model(await octocat.GetJsonAsync("/v1/prices", Ct), "claude-opus-5-5")
            .GetProperty("cacheReadPerMTok").ValueKind.ShouldBe(JsonValueKind.Null);

        _host.Time.Advance(TimeSpan.FromDays(10)); // 2026-12-12: the rows valid from 2026-12-11 apply
        var later = await _host.SignInAsync(1, "octocat", Ct);
        var opus = Model(await later.GetJsonAsync("/v1/prices", Ct), "claude-opus-5-5");

        (opus.GetProperty("cacheReadPerMTok").GetDecimal(), opus.GetProperty("cacheWritePerMTok").GetDecimal(),
            opus.GetProperty("cacheWriteLongPerMTok").GetDecimal()).ShouldBe((0.2m, 5m, 8m));
    }

    [Fact]
    public async Task ModelSwap_PricesCachedInputAtTheTargetsCachePrices()
    {
        _host.Time.Advance(TimeSpan.FromDays(10)); // 2026-12-12: the cache prices of 2026-12-11 apply
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.NewGuid();
        var start = Now.AddHours(-1);
        using var cache = JsonDocument.Parse(
            """{"gen_ai.usage.cache_read.input_tokens": 8000, "gen_ai.usage.cache_creation.input_tokens": 1000}""");
        var call = Llm(trace, 2, start, 500, "openai", "gpt-4.1", 10_000, 1_000) with { Attributes = cache.RootElement.Clone() };
        await SeedAsync(projectId, [Root(trace, start, new IngestTrace("answer_ticket", null, null, [], null)), call], Now);

        var swap = await octocat.GetJsonAsync(
            $"/v1/projects/{projectId}/simulations/model-swap?targetProvider=anthropic&targetModel=claude-sonnet-4-6", Ct);

        var totals = swap.GetProperty("totals");
        (totals.GetProperty("cacheReadTokens").GetInt64(), totals.GetProperty("cacheWriteTokens").GetInt64()).ShouldBe((8_000L, 1_000L));
        // Recorded on gpt-4.1 ($2 input, $0.50 cached, no write price, $8 output):
        //   (1,000 × 2 + 8,000 × 0.50 + 1,000 × 2 + 1,000 × 8) / 10⁶ = $0.016.
        // On Claude Sonnet 4.6 ($3 input, $0.30 read, $3.75 write, $15 output):
        //   (1,000 × 3 + 8,000 × 0.30 + 1,000 × 3.75 + 1,000 × 15) / 10⁶ = $0.02415.
        Costs(totals).ShouldBe((1L, 0.016m, 0.02415m));
        swap.GetProperty("target").GetProperty("cacheReadPerMTok").GetDecimal().ShouldBe(0.3m);
    }

    [Fact]
    public async Task ModelSwap_RepricesTheRecordedCalls_PerDayFeatureUserAndModel()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var (yesterday, recent, earlier) = (Now.AddDays(-1), Now.AddHours(-1), Now.AddHours(-2));
        await SeedTrafficAsync(projectId, yesterday, recent, earlier);

        var swap = await octocat.GetJsonAsync(
            $"/v1/projects/{projectId}/simulations/model-swap?targetProvider=OpenAI&targetModel=gpt-4.1-mini-2025-04-14", Ct);

        var target = swap.GetProperty("target");
        (target.GetProperty("provider").GetString(), target.GetProperty("model").GetString()).ShouldBe(("openai", "gpt-4.1-mini"));
        swap.GetProperty("source").ValueKind.ShouldBe(JsonValueKind.Null);
        (swap.GetProperty("to").GetDateTimeOffset() - swap.GetProperty("from").GetDateTimeOffset()).ShouldBe(TimeSpan.FromDays(30));

        // gpt-4.1 at $2/$8, claude-sonnet-5-5 at $2/$10 and gpt-4.1-mini at $0.40/$1.60 per million tokens.
        Costs(swap.GetProperty("totals")).ShouldBe((4L, 0.02528m, 0.00524m));
        swap.GetProperty("totals").GetProperty("inputTokens").GetInt64().ShouldBe(6_500);
        swap.GetProperty("unpricedCalls").GetInt64().ShouldBe(1);

        var days = swap.GetProperty("days").EnumerateArray().ToList();
        days.Select(d => d.GetProperty("day").GetString()).ShouldBe(
            new[] { Day(yesterday), Day(recent), Day(earlier) }.Distinct().Order(StringComparer.Ordinal));
        days.Sum(d => d.GetProperty("recordedCostUsd").GetDecimal()).ShouldBe(0.02528m);

        swap.GetProperty("features").EnumerateArray()
            .Select(f => (f.GetProperty("name").GetString(), Costs(f)))
            .ShouldBe([("summarize", (1L, 0.014m, 0.0028m)), ("answer_ticket", (2L, 0.011m, 0.00216m)), ("classify", (1L, 0.00028m, 0.00028m))]);
        swap.GetProperty("users").EnumerateArray()
            .Select(u => (u.GetProperty("userRef").GetString(), Costs(u)))
            .ShouldBe([("user-2", (1L, 0.014m, 0.0028m)), ("user-1", (2L, 0.011m, 0.00216m))]);

        var models = swap.GetProperty("models").EnumerateArray().ToList();
        models.Select(m => m.GetProperty("model").GetString()).ShouldBe(["gpt-4.1", "claude-sonnet-5-5", "gpt-4.1-mini", "secret-model"]);
        models[^1].GetProperty("unpricedCalls").GetInt64().ShouldBe(1);
        models[^1].GetProperty("calls").GetInt64().ShouldBe(0);

        var latency = swap.GetProperty("latency");
        latency.GetProperty("recorded").GetProperty("calls").GetInt64().ShouldBe(5);
        latency.GetProperty("target").GetProperty("calls").GetInt64().ShouldBe(1);
        latency.GetProperty("target").GetProperty("p50Ms").GetDouble().ShouldBe(300, tolerance: 30);
    }

    [Fact]
    public async Task ModelSwap_OfOneSourceModel_LeavesTheOtherCallsOut()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedTrafficAsync(projectId, Now.AddDays(-1), Now.AddHours(-1), Now.AddHours(-2));

        var swap = await octocat.GetJsonAsync(
            $"/v1/projects/{projectId}/simulations/model-swap?targetProvider=openai&targetModel=gpt-4.1-mini&sourceProvider=OpenAI&sourceModel=gpt-4.1", Ct);

        var source = swap.GetProperty("source");
        (source.GetProperty("provider").GetString(), source.GetProperty("model").GetString()).ShouldBe(("openai", "gpt-4.1"));
        Costs(swap.GetProperty("totals")).ShouldBe((2L, 0.02m, 0.004m));
        swap.GetProperty("unpricedCalls").GetInt64().ShouldBe(0);
        swap.GetProperty("features").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ShouldBe(["summarize", "answer_ticket"]);
        swap.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("model").GetString()).ShouldBe(["gpt-4.1"]);
        swap.GetProperty("latency").GetProperty("recorded").GetProperty("calls").GetInt64().ShouldBe(2);
    }

    [Fact]
    public async Task ModelSwap_OfAQuietProject_IsEmpty_AndOutsidersSeeNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/simulations/model-swap?targetProvider=openai&targetModel=gpt-5-nano";

        var swap = await octocat.GetJsonAsync(path, Ct);

        Costs(swap.GetProperty("totals")).ShouldBe((0L, 0m, 0m));
        swap.GetProperty("days").GetArrayLength().ShouldBe(0);
        swap.GetProperty("latency").GetProperty("target").GetProperty("p50Ms").ValueKind.ShouldBe(JsonValueKind.Null);

        var hubot = await _host.SignInAsync(2, "hubot", Ct);
        await ShouldBeProblemAsync(await hubot.GetAsync(path, Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(
            await hubot.GetAsync($"/v1/projects/{projectId}/simulations/model-swap?targetModel=bogus", Ct), HttpStatusCode.NotFound, "not_found");
    }

    [Theory]
    [InlineData("", "targetProvider")]
    [InlineData("?targetProvider=openai", "targetModel")]
    [InlineData("?targetProvider=openai&targetModel=gpt-2", "targetModel")]
    [InlineData("?targetProvider=openai&targetModel=gpt-4.1&sourceProvider=openai", "sourceModel")]
    [InlineData("?targetProvider=openai&targetModel=gpt-4.1&sourceModel=gpt-4.1", "sourceProvider")]
    [InlineData("?targetProvider=openai&targetModel=gpt-4.1&from=2026-10-01T00:00:00Z&to=2026-12-01T00:00:00Z", "from")]
    [InlineData("?targetProvider=openai&targetModel=gpt%01", "targetModel")]
    public async Task ModelSwap_RejectsInvalidParameters(string query, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await ShouldBeProblemAsync(
            await octocat.GetAsync($"/v1/projects/{projectId}/simulations/model-swap{query}", Ct), HttpStatusCode.BadRequest, "validation_failed");

        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    /// <summary>Two support traces, one with a call to a model Pulse cannot price, and one call to the target.</summary>
    private async Task SeedTrafficAsync(Guid projectId, DateTimeOffset yesterday, DateTimeOffset recent, DateTimeOffset earlier)
    {
        var (ticket, summary, classify) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedAsync(projectId,
        [
            Root(ticket, yesterday, new IngestTrace("answer_ticket", "user-1", null, [], null)),
            Llm(ticket, 2, yesterday, 1_200, "openai", "gpt-4.1", 1_000, 500),
            Llm(ticket, 3, yesterday.AddSeconds(2), 900, "anthropic", "claude-sonnet-5-5", 2_000, 100),
        ], yesterday);
        await SeedAsync(projectId,
        [
            Root(summary, recent, new IngestTrace("summarize", "user-2", null, [], null)),
            Llm(summary, 2, recent, 2_000, "openai", "gpt-4.1", 3_000, 1_000),
            Llm(summary, 3, recent.AddSeconds(3), 500, "acme", "secret-model", 100, 10),
            Root(classify, earlier, new IngestTrace("classify", null, null, [], null)),
            Llm(classify, 2, earlier, 300, "openai", "gpt-4.1-mini", 500, 50),
        ], Now);
    }

    private static JsonElement Model(JsonElement prices, string model) =>
        prices.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("model").GetString() == model);

    private static (long Calls, decimal Recorded, decimal Simulated) Costs(JsonElement line) => (
        line.GetProperty("calls").GetInt64(),
        line.GetProperty("recordedCostUsd").GetDecimal(),
        line.GetProperty("simulatedCostUsd").GetDecimal());

    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans, DateTimeOffset receivedAt) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), receivedAt, spans)], Ct));

    private static IngestSpan Root(Guid trace, DateTimeOffset start, IngestTrace info) =>
        new(trace, 1, null, SpanKind.Agent, info.Name ?? "root", start, start.AddSeconds(5), SpanStatus.Ok, null,
            null, null, null, null, null, null, null, info);

    private static IngestSpan Llm(
        Guid trace, long spanId, DateTimeOffset start, double milliseconds, string provider, string model, int inputTokens, int outputTokens) =>
        new(trace, spanId, 1, SpanKind.Llm, "chat", start, start.AddMilliseconds(milliseconds), SpanStatus.Ok, null,
            provider, model, inputTokens, outputTokens, null, null, null, null);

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
