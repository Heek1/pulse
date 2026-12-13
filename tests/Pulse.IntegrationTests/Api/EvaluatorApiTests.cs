extern alias api;

using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;
using EvaluatorEndpoints = api::Pulse.Api.Management.EvaluatorEndpoints;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Evaluators (decision 0044): owners add, change, remove and check recent calls,
/// each change audited; members read results and preview rules; outsiders see nothing.
/// </summary>
public sealed class EvaluatorApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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

    private static object Judge(
        string? name = "Polite",
        string? criterion = "Answers politely.",
        int? samplePercent = null,
        int? dailyLimit = null,
        bool? enabled = null,
        string? kind = "judge") =>
        new { name, kind, criterion, judgeProvider = "anthropic", judgeModel = "claude-haiku-5-5", samplePercent, dailyLimit, enabled };

    private static string Key(string label) => $"test-{label}-{new string('k', 24)}-9z9z";

    private static object Evaluator(
        string? name = "Mentions a refund",
        string? rule = "contains",
        string? value = "refund",
        string? spanName = null,
        string? model = null,
        bool? enabled = null,
        string? kind = null) => new { name, kind, rule, value, spanName, model, enabled };

    [Fact]
    public async Task AnOwnersNewEvaluator_IsListed_AndAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);

        var created = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/projects/{projectId}/evaluators", Evaluator(spanName: "answer"), HttpStatusCode.Created, Ct);

        var id = created.GetProperty("id").GetGuid();
        (created.GetProperty("name").GetString(), created.GetProperty("kind").GetString(), created.GetProperty("rule").GetString())
            .ShouldBe(("Mentions a refund", "rule", "contains"));
        (created.GetProperty("value").GetString(), created.GetProperty("spanName").GetString()).ShouldBe(("refund", "answer"));
        created.GetProperty("model").ValueKind.ShouldBe(JsonValueKind.Null);
        created.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        created.GetProperty("createdAt").GetDateTimeOffset().ShouldBe(Now);

        var listed = await octocat.GetJsonAsync($"/v1/projects/{projectId}/evaluators", Ct);
        listed.GetProperty("evaluators").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid().ShouldBe(id);
        (listed.GetProperty("days").GetInt32(), listed.GetProperty("maxEvaluators").GetInt32()).ShouldBe((7, 20));
        listed.GetProperty("tallies").GetArrayLength().ShouldBe(0);

        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct)).GetProperty("items")[0];
        entry.GetProperty("action").GetString().ShouldBe("evaluator.created");
        entry.GetProperty("subject").GetString().ShouldBe(id.ToString());
        entry.GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(new Dictionary<string, string>
        {
            ["enabled"] = "true",
            ["kind"] = "rule",
            ["name"] = "Mentions a refund",
            ["rule"] = "contains",
            ["spanName"] = "answer",
            ["value"] = "refund",
        });
    }

    [Fact]
    public async Task Members_ReadAndPreview_OnlyOwnersChange_AndOutsidersSeeNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        var path = $"/v1/projects/{projectId}/evaluators";
        var id = (await octocat.SendJsonAsync(HttpMethod.Post, path, Evaluator(), HttpStatusCode.Created, Ct)).GetProperty("id").GetGuid();

        (await mona.GetJsonAsync(path, Ct)).GetProperty("evaluators").GetArrayLength().ShouldBe(1);
        (await mona.GetJsonAsync($"{path}/{id}/results", Ct)).GetProperty("results").GetArrayLength().ShouldBe(0);
        await mona.SendJsonAsync(HttpMethod.Post, $"{path}/preview", Evaluator(name: null), HttpStatusCode.OK, Ct);

        (HttpMethod, string, object?)[] changes =
        [
            (HttpMethod.Post, path, Evaluator()),
            (HttpMethod.Put, $"{path}/{id}", Evaluator()),
            (HttpMethod.Delete, $"{path}/{id}", null),
            (HttpMethod.Post, $"{path}/{id}/check-recent", null),
        ];
        foreach (var (method, route, body) in changes)
        {
            (await mona.SendJsonAsync(method, route, body, HttpStatusCode.Forbidden, Ct)).GetProperty("code").GetString().ShouldBe("forbidden");
            await hubot.SendJsonAsync(method, route, body, HttpStatusCode.NotFound, Ct);
        }

        foreach (var route in new[] { path, $"{path}/{id}/results" })
        {
            using var response = await hubot.GetAsync(route, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        await hubot.SendJsonAsync(HttpMethod.Post, $"{path}/preview", Evaluator(name: null), HttpStatusCode.NotFound, Ct);
        (await _host.WithDatabaseAsync(db => db.Evaluators.CountAsync(Ct))).ShouldBe(1);
    }

    [Theory]
    [InlineData("""{"name":" ","rule":"contains","value":"x"}""", "name")]
    [InlineData("""{"name":"A","kind":"model","rule":"contains","value":"x"}""", "kind")]
    [InlineData("""{"name":"A","kind":"judge","rule":"contains","value":"x"}""", "rule")]
    [InlineData("""{"name":"A","rule":"json","criterion":"Polite."}""", "criterion")]
    [InlineData("""{"name":"A","rule":"json","dailyLimit":5}""", "dailyLimit")]
    [InlineData("""{"name":"A","kind":"judge","judgeProvider":"anthropic","judgeModel":"claude-haiku-5-5"}""", "criterion")]
    [InlineData("""{"name":"A","kind":"judge","criterion":"Polite.","judgeProvider":"google","judgeModel":"gemini-3"}""", "judgeProvider")]
    [InlineData("""{"name":"A","kind":"judge","criterion":"Polite.","judgeProvider":"anthropic"}""", "judgeModel")]
    [InlineData("""{"name":"A","kind":"judge","criterion":"Polite.","judgeProvider":"anthropic","judgeModel":"m","samplePercent":0}""", "samplePercent")]
    [InlineData("""{"name":"A","kind":"judge","criterion":"Polite.","judgeProvider":"anthropic","judgeModel":"m","dailyLimit":10001}""", "dailyLimit")]
    [InlineData("""{"name":"A","rule":"regex","value":"x"}""", "rule")]
    [InlineData("""{"name":"A","rule":"contains"}""", "value")]
    [InlineData("""{"name":"A","rule":"matches","value":"(?=x)"}""", "value")]
    [InlineData("""{"name":"A","rule":"json","value":"x"}""", "value")]
    [InlineData("""{"name":"A","rule":"max_length","value":"0"}""", "value")]
    [InlineData("""{"name":"A","rule":"json","spanName":""}""", "spanName")]
    [InlineData("""{"name":"A","rule":"json","model":"has space"}""", "model")]
    public async Task InvalidEvaluators_AreRefused_WithTheField(string json, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/projects/{projectId}/evaluators", JsonSerializer.Deserialize<JsonElement>(json), HttpStatusCode.BadRequest, Ct);

        problem.GetProperty("code").GetString().ShouldBe("validation_failed");
        problem.GetProperty("errors").EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe(field);
    }

    [Fact]
    public async Task AProject_HoldsAtMostTwentyEvaluators()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/evaluators";
        for (var i = 0; i < 20; i++)
        {
            await octocat.SendJsonAsync(HttpMethod.Post, path, Evaluator(name: $"Rule {i}"), HttpStatusCode.Created, Ct);
        }

        var problem = await octocat.SendJsonAsync(HttpMethod.Post, path, Evaluator(), HttpStatusCode.Conflict, Ct);

        problem.GetProperty("code").GetString().ShouldBe("limit_reached");
    }

    [Fact]
    public async Task AChange_RecordsOnlyWhatChanged_AndAnUnchangedSaveRecordsNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/evaluators";
        var id = (await octocat.SendJsonAsync(HttpMethod.Post, path, Evaluator(spanName: "answer"), HttpStatusCode.Created, Ct)).GetProperty("id").GetGuid();
        _host.Time.Advance(TimeSpan.FromMinutes(5));

        var changed = await octocat.SendJsonAsync(
            HttpMethod.Put, $"{path}/{id}", Evaluator(rule: "not_contains", value: "as an AI", enabled: false), HttpStatusCode.OK, Ct);
        await octocat.SendJsonAsync(
            HttpMethod.Put, $"{path}/{id}", Evaluator(rule: "not_contains", value: "as an AI"), HttpStatusCode.OK, Ct);

        (changed.GetProperty("rule").GetString(), changed.GetProperty("enabled").GetBoolean()).ShouldBe(("not_contains", false));
        changed.GetProperty("updatedAt").GetDateTimeOffset().ShouldBe(Now);
        var entries = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=5", Ct)).GetProperty("items");
        entries[0].GetProperty("action").GetString().ShouldBe("evaluator.updated");
        entries[0].GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(new Dictionary<string, string>
        {
            ["enabled"] = "false",
            ["name"] = "Mentions a refund",
            ["rule"] = "not_contains",
            ["spanName"] = string.Empty,
            ["value"] = "as an AI",
        });
        entries[1].GetProperty("action").GetString().ShouldBe("evaluator.created");
    }

    [Fact]
    public async Task Preview_ChecksTheMostRecentMatchingCalls_AndStoresNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.CreateVersion7();
        await SeedAsync(projectId, [
            Call(trace, 1, "answer", "gpt-5", "\"Your refund is on its way.\"", secondsAgo: 30),
            Call(trace, 2, "answer", "gpt-5", "\"We cannot help.\"", secondsAgo: 20),
            Call(trace, 3, "answer", "gpt-5", null, secondsAgo: 10),
            Call(trace, 4, "draft", "gpt-5", "\"refund\"", secondsAgo: 5),
        ]);

        var preview = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/projects/{projectId}/evaluators/preview", Evaluator(name: null, spanName: "answer"), HttpStatusCode.OK, Ct);

        var calls = preview.GetProperty("calls").EnumerateArray().ToList();
        calls.Select(c => c.GetProperty("spanId").GetString()).ShouldBe([TraceIds.FormatSpanId(3), TraceIds.FormatSpanId(2), TraceIds.FormatSpanId(1)]);
        calls.Select(c => c.GetProperty("passed").ValueKind).ShouldBe([JsonValueKind.Null, JsonValueKind.False, JsonValueKind.True]);
        calls[0].GetProperty("reason").GetString().ShouldBe("Stored without its reply, so it is not checked.");
        calls[2].GetProperty("traceId").GetString().ShouldBe(TraceIds.FormatTraceId(trace));
        (await ScalarAsync<long>("SELECT count(*) FROM eval_results")).ShouldBe(0);
    }

    [Fact]
    public async Task CheckRecent_StoresResultsForRecentCalls_ThatTheListsAndTalliesShow()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.CreateVersion7();
        await SeedAsync(projectId, [
            Call(trace, 1, "answer", "gpt-5", "\"Your refund is on its way.\"", secondsAgo: 30),
            Call(trace, 2, "answer", "gpt-5-mini", "\"We cannot help.\"", secondsAgo: 20),
            Call(trace, 3, "answer", "gpt-5", null, secondsAgo: 10),
        ]);
        var path = $"/v1/projects/{projectId}/evaluators";
        var id = (await octocat.SendJsonAsync(HttpMethod.Post, path, Evaluator(), HttpStatusCode.Created, Ct)).GetProperty("id").GetGuid();

        var checkedCalls = await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{id}/check-recent", null, HttpStatusCode.OK, Ct);

        (checkedCalls.GetProperty("checked").GetInt32(), checkedCalls.GetProperty("passed").GetInt32(), checkedCalls.GetProperty("skipped").GetInt32())
            .ShouldBe((2, 1, 1));
        var failures = (await octocat.GetJsonAsync($"{path}/{id}/results?failed=true", Ct)).GetProperty("results").EnumerateArray().ToList();
        var failure = failures.ShouldHaveSingleItem();
        (failure.GetProperty("spanId").GetString(), failure.GetProperty("model").GetString(), failure.GetProperty("reason").GetString())
            .ShouldBe((TraceIds.FormatSpanId(2), "gpt-5-mini", "Does not contain \"refund\"."));
        (await octocat.GetJsonAsync($"{path}/{id}/results", Ct)).GetProperty("results").GetArrayLength().ShouldBe(2);

        var tallies = (await octocat.GetJsonAsync(path, Ct)).GetProperty("tallies").EnumerateArray()
            .Select(t => (t.GetProperty("model").GetString(), t.GetProperty("passed").GetInt64(), t.GetProperty("checked").GetInt64()))
            .ToList();
        tallies.ShouldBe([("gpt-5", 1L, 1L), ("gpt-5-mini", 0L, 1L)], ignoreOrder: true);

        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct)).GetProperty("items")[0];
        entry.GetProperty("action").GetString().ShouldBe("evaluator.checked_recent");
        entry.GetProperty("details").GetProperty("calls").GetString().ShouldBe("2");

        // Checking again replaces the results instead of adding to them.
        await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{id}/check-recent", null, HttpStatusCode.OK, Ct);
        (await ScalarAsync<long>("SELECT count(*) FROM eval_results")).ShouldBe(2);
    }

    [Fact]
    public async Task ATrace_ShowsTheResultsOnItsSpans_UnderTheEvaluatorsCurrentName()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var trace = Guid.CreateVersion7();
        await SeedAsync(projectId, [
            Call(trace, 1, "answer", "gpt-5", "\"Your refund is on its way.\"", secondsAgo: 30),
            Call(trace, 2, "answer", "gpt-5-mini", "\"We cannot help.\"", secondsAgo: 20),
        ]);
        var path = $"/v1/projects/{projectId}/evaluators";
        var id = (await octocat.SendJsonAsync(HttpMethod.Post, path, Evaluator(), HttpStatusCode.Created, Ct)).GetProperty("id").GetGuid();
        await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{id}/check-recent", null, HttpStatusCode.OK, Ct);
        await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{id}", Evaluator(name: "Offers a refund"), HttpStatusCode.OK, Ct);

        var detail = await octocat.GetJsonAsync($"/v1/projects/{projectId}/traces/{TraceIds.FormatTraceId(trace)}", Ct);

        detail.GetProperty("evals").EnumerateArray()
            .Select(e => (e.GetProperty("spanId").GetString(), e.GetProperty("evaluatorId").GetGuid(), e.GetProperty("name").GetString(), e.GetProperty("passed").GetBoolean()))
            .ToList()
            .ShouldBe([(TraceIds.FormatSpanId(1), id, "Offers a refund", true), (TraceIds.FormatSpanId(2), id, "Offers a refund", false)]);
    }

    [Fact]
    public async Task RemovingAnEvaluator_RemovesItsResults_AndIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await SeedAsync(projectId, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"refund\"", secondsAgo: 10)]);
        var path = $"/v1/projects/{projectId}/evaluators";
        var id = (await octocat.SendJsonAsync(HttpMethod.Post, path, Evaluator(), HttpStatusCode.Created, Ct)).GetProperty("id").GetGuid();
        await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{id}/check-recent", null, HttpStatusCode.OK, Ct);
        (await ScalarAsync<long>("SELECT count(*) FROM eval_results")).ShouldBe(1);

        using (var response = await octocat.SendAsync(HttpMethod.Delete, $"{path}/{id}", null, Ct))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await ScalarAsync<long>("SELECT count(*) FROM eval_results")).ShouldBe(0);
        (await octocat.GetJsonAsync(path, Ct)).GetProperty("evaluators").GetArrayLength().ShouldBe(0);
        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct)).GetProperty("items")[0];
        entry.GetProperty("action").GetString().ShouldBe("evaluator.removed");
        using var missing = await octocat.GetAsync($"{path}/{id}/results", Ct);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnEnabledJudge_NeedsTheProjectsKey_AndIsSavedWithItsDefaults()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/evaluators";

        var missing = await octocat.SendJsonAsync(HttpMethod.Post, path, Judge(), HttpStatusCode.Conflict, Ct);
        missing.GetProperty("code").GetString().ShouldBe("provider_key_missing");
        missing.GetProperty("title").GetString().ShouldBe("No Anthropic key.");
        await octocat.SendJsonAsync(HttpMethod.Post, path, Judge(name: "Off for now", enabled: false), HttpStatusCode.Created, Ct);

        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/anthropic", new { key = Key("anthropic") }, HttpStatusCode.OK, Ct);
        var created = await octocat.SendJsonAsync(HttpMethod.Post, path, Judge(criterion: "  Answers politely.  "), HttpStatusCode.Created, Ct);

        created.GetProperty("kind").GetString().ShouldBe("judge");
        (created.GetProperty("rule").ValueKind, created.GetProperty("value").ValueKind).ShouldBe((JsonValueKind.Null, JsonValueKind.Null));
        (created.GetProperty("criterion").GetString(), created.GetProperty("judgeProvider").GetString(), created.GetProperty("judgeModel").GetString())
            .ShouldBe(("Answers politely.", "anthropic", "claude-haiku-5-5"));
        (created.GetProperty("samplePercent").GetInt32(), created.GetProperty("dailyLimit").GetInt32()).ShouldBe((10, 200));
        (created.GetProperty("lastError").ValueKind, created.GetProperty("lastErrorAt").ValueKind).ShouldBe((JsonValueKind.Null, JsonValueKind.Null));

        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct)).GetProperty("items")[0];
        entry.GetProperty("action").GetString().ShouldBe("evaluator.created");
        entry.GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(new Dictionary<string, string>
        {
            ["criterion"] = "Answers politely.",
            ["dailyLimit"] = "200",
            ["enabled"] = "true",
            ["judgeModel"] = "claude-haiku-5-5",
            ["judgeProvider"] = "anthropic",
            ["kind"] = "judge",
            ["name"] = "Polite",
            ["samplePercent"] = "10",
        });
    }

    [Fact]
    public async Task AJudge_KeepsItsKind_CanBeTurnedOffWithoutAKey_AndIsNeitherPreviewedNorRunOnRecentCalls()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/evaluators";
        var keyPath = $"/v1/projects/{projectId}/provider-keys/anthropic";
        await octocat.SendJsonAsync(HttpMethod.Put, keyPath, new { key = Key("anthropic") }, HttpStatusCode.OK, Ct);
        var id = (await octocat.SendJsonAsync(HttpMethod.Post, path, Judge(), HttpStatusCode.Created, Ct)).GetProperty("id").GetGuid();

        // Left out, the kind stays a judge's.
        var changed = await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{id}", Judge(kind: null, samplePercent: 25, dailyLimit: 50), HttpStatusCode.OK, Ct);
        (changed.GetProperty("kind").GetString(), changed.GetProperty("samplePercent").GetInt32(), changed.GetProperty("dailyLimit").GetInt32())
            .ShouldBe(("judge", 25, 50));
        (await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{id}", Evaluator(kind: "rule"), HttpStatusCode.BadRequest, Ct))
            .GetProperty("errors").EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe("kind");

        await octocat.SendJsonAsync(HttpMethod.Delete, keyPath, null, HttpStatusCode.NoContent, Ct);
        (await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{id}", Judge(kind: null), HttpStatusCode.Conflict, Ct))
            .GetProperty("code").GetString().ShouldBe("provider_key_missing");
        (await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{id}", Judge(kind: null, enabled: false), HttpStatusCode.OK, Ct))
            .GetProperty("enabled").GetBoolean().ShouldBeFalse();

        (await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/preview", Judge(name: null), HttpStatusCode.BadRequest, Ct))
            .GetProperty("errors").EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe("kind");
        (await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{id}/check-recent", null, HttpStatusCode.Conflict, Ct))
            .GetProperty("code").GetString().ShouldBe("judge_grades_new_calls");
    }

    [Fact]
    public async Task TheList_ShowsWhatEachJudgeSpentADay_AndItsLastError()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/evaluators";
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/anthropic", new { key = Key("anthropic") }, HttpStatusCode.OK, Ct);
        var id = (await octocat.SendJsonAsync(HttpMethod.Post, path, Judge(), HttpStatusCode.Created, Ct)).GetProperty("id").GetGuid();
        var today = DateOnly.FromDateTime(Now.UtcDateTime);
        await ExecuteAsync(
            $"""
            INSERT INTO evaluator_usage (evaluator_id, day, calls, input_tokens, output_tokens, cost_usd, unpriced)
            VALUES ('{id}', '{today:yyyy-MM-dd}', 3, 3000, 300, 0.00045, 1),
                   ('{id}', '{today.AddDays(-7):yyyy-MM-dd}', 9, 9000, 900, 0.00135, 0);
            UPDATE evaluators SET last_error = 'key_rejected', last_error_at = '{Now:O}' WHERE id = '{id}';
            """);

        var listed = await octocat.GetJsonAsync(path, Ct);

        var usage = listed.GetProperty("usage").EnumerateArray().ShouldHaveSingleItem(); // a week is today and the 6 days before
        usage.GetProperty("evaluatorId").GetGuid().ShouldBe(id);
        usage.GetProperty("day").GetString().ShouldBe(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        (usage.GetProperty("calls").GetInt32(), usage.GetProperty("inputTokens").GetInt64(), usage.GetProperty("outputTokens").GetInt64())
            .ShouldBe((3, 3000L, 300L));
        (usage.GetProperty("costUsd").GetDecimal(), usage.GetProperty("unpriced").GetInt32()).ShouldBe((0.00045m, 1));

        var judge = listed.GetProperty("evaluators").EnumerateArray().ShouldHaveSingleItem();
        judge.GetProperty("lastError").GetString().ShouldBe("key_rejected");
        judge.GetProperty("lastErrorAt").GetDateTimeOffset().ShouldBe(Now);
        (await octocat.GetJsonAsync($"{path}?days=8", Ct)).GetProperty("usage").GetArrayLength().ShouldBe(2);
    }

    [Theory]
    [InlineData("2026-12-12T15:30:00Z", 1, "2026-12-12T00:00:00Z")]
    [InlineData("2026-12-12T15:30:00Z", 7, "2026-12-06T00:00:00Z")]
    [InlineData("2026-12-12T01:00:00+02:00", 7, "2026-12-05T00:00:00Z")]
    public void Windows_AreWholeUtcDays_TodayIncluded(string now, int days, string start) =>
        EvaluatorEndpoints.StartOfDays(DateTimeOffset.Parse(now, CultureInfo.InvariantCulture), days)
            .ShouldBe(DateTimeOffset.Parse(start, CultureInfo.InvariantCulture));

    [Fact]
    public async Task Days_AreBetweenOneAndThirty()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        foreach (var days in new[] { 0, 31 })
        {
            using var response = await octocat.GetAsync($"/v1/projects/{projectId}/evaluators?days={days}", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await octocat.GetJsonAsync($"/v1/projects/{projectId}/evaluators?days=30", Ct)).GetProperty("days").GetInt32().ShouldBe(30);
    }

    private IngestSpan Call(Guid trace, long spanId, string name, string model, string? output, int secondsAgo)
    {
        var start = Now.AddSeconds(-secondsAgo);
        return new IngestSpan(
            trace, spanId, null, SpanKind.Llm, name, start, start.AddMilliseconds(500), SpanStatus.Ok, null,
            "openai", model, 10, 5, null, output is null ? null : JsonDocument.Parse(output).RootElement.Clone(), null, null);
    }

    private Task SeedAsync(Guid projectId, IReadOnlyList<IngestSpan> spans) =>
        _host.WithServicesAsync(services => services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), Now, spans)], Ct));

    private Task ExecuteAsync(string sql) => _host.WithServicesAsync(async services =>
    {
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    });

    private async Task<T> ScalarAsync<T>(string sql)
    {
        T value = default!;
        await _host.WithServicesAsync(async services =>
        {
            await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
            value = (T)(await command.ExecuteScalarAsync(Ct))!;
        });
        return value;
    }
}
