using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Data.Budgets;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Budget Guard (decision 0026): owners set a budget, which is audited, evaluated
/// from the rollups and published at once; the SDK reads the guard state with the
/// project's key; the worker keeps it fresh; members only read.
/// </summary>
public sealed class BudgetApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private DashboardHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>12:00 on 2 December 2026.</summary>
    private DateTimeOffset Now => _host.Time.GetUtcNow();

    private DateTimeOffset Today => new(Now.Year, Now.Month, Now.Day, 0, 0, 0, TimeSpan.Zero);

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
    public async Task Forecast_IsShownWithoutABudget()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await SeedWeekAsync(projectId);

        var response = await octocat.GetJsonAsync($"/v1/projects/{projectId}/budget", Ct);

        response.GetProperty("budget").ValueKind.ShouldBe(JsonValueKind.Null);
        var status = response.GetProperty("status");
        (status.GetProperty("state").GetString(), status.GetProperty("period").ValueKind).ShouldBe(("ok", JsonValueKind.Null));
        var day = status.GetProperty("day");
        day.GetProperty("spentUsd").GetDecimal().ShouldBe(6m);
        day.GetProperty("midUsd").GetDecimal().ShouldBe(16m); // five more hours at $2, as on every day of the last week
        day.GetProperty("limitUsd").ValueKind.ShouldBe(JsonValueKind.Null);
        day.GetProperty("start").GetDateTimeOffset().ShouldBe(Today);
        day.GetProperty("actual").GetArrayLength().ShouldBe(13); // midnight to noon
        day.GetProperty("cone")[0].GetProperty("at").GetDateTimeOffset().ShouldBe(Now);
        var month = status.GetProperty("month");
        month.GetProperty("spentUsd").GetDecimal().ShouldBe(22m);
        month.GetProperty("midUsd").GetDecimal().ShouldBe(22m + (16m * 29.5m));
    }

    [Fact]
    public async Task Budget_SavedByAnOwner_IsAudited_AndServedToTheSdk_UntilItIsRemoved()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await SeedWeekAsync(projectId);
        var key = (await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "sdk" }, HttpStatusCode.Created, Ct))
            .GetProperty("key").GetString()!;
        var path = $"/v1/projects/{projectId}/budget";

        (await GuardAsync(key)).GetProperty("active").GetBoolean().ShouldBeFalse();

        var body = new { dailyUsd = 5m, monthlyUsd = 400m, policy = "block" };
        var saved = await octocat.SendJsonAsync(HttpMethod.Put, path, body, HttpStatusCode.OK, Ct);

        var budget = saved.GetProperty("budget");
        (budget.GetProperty("dailyUsd").GetDecimal(), budget.GetProperty("monthlyUsd").GetDecimal()).ShouldBe((5m, 400m));
        budget.GetProperty("policy").GetString().ShouldBe("block");
        budget.GetProperty("updatedAt").GetDateTimeOffset().ShouldBe(Now);
        var status = saved.GetProperty("status");
        (status.GetProperty("state").GetString(), status.GetProperty("period").GetString()).ShouldBe(("exceeded", "day"));
        status.GetProperty("month").GetProperty("state").GetString().ShouldBe("nearing"); // $494 expected against $400

        var guard = await GuardAsync(key);
        guard.GetProperty("active").GetBoolean().ShouldBeTrue();
        (guard.GetProperty("state").GetString(), guard.GetProperty("period").GetString(), guard.GetProperty("policy").GetString())
            .ShouldBe(("exceeded", "day", "block"));
        (guard.GetProperty("spentUsd").GetDecimal(), guard.GetProperty("limitUsd").GetDecimal()).ShouldBe((6m, 5m));
        guard.GetProperty("downgrades").GetArrayLength().ShouldBe(0);
        guard.GetProperty("refreshSeconds").GetInt32().ShouldBe(30);

        await octocat.SendJsonAsync(HttpMethod.Put, path, body, HttpStatusCode.OK, Ct); // no change, no entry
        await octocat.SendJsonAsync(HttpMethod.Delete, path, null, HttpStatusCode.NoContent, Ct);
        await octocat.SendJsonAsync(HttpMethod.Delete, path, null, HttpStatusCode.NoContent, Ct); // already gone

        (await GuardAsync(key)).GetProperty("active").GetBoolean().ShouldBeFalse();
        (await octocat.GetJsonAsync(path, Ct)).GetProperty("budget").ValueKind.ShouldBe(JsonValueKind.Null);

        var items = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=3", Ct))
            .GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("action").GetString()).ShouldBe(["budget.removed", "budget.updated", "key.created"]);
        items[1].GetProperty("projectId").GetGuid().ShouldBe(projectId);
        items[1].GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(new Dictionary<string, string>
        {
            ["dailyUsd"] = "5.00",
            ["monthlyUsd"] = "400.00",
            ["policy"] = "block",
        });
    }

    [Fact]
    public async Task Downgrades_AreServedOnlyWithADowngradePolicy()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = (await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "sdk" }, HttpStatusCode.Created, Ct))
            .GetProperty("key").GetString()!;
        var pairs = new[] { new { provider = "openai", from = "gpt-4.1", to = "gpt-4.1-mini" } };

        await octocat.SendJsonAsync(
            HttpMethod.Put, $"/v1/projects/{projectId}/budget", new { monthlyUsd = 100m, policy = "downgrade", downgrades = pairs }, HttpStatusCode.OK, Ct);

        var guard = await GuardAsync(key);
        (guard.GetProperty("state").GetString(), guard.GetProperty("policy").GetString()).ShouldBe(("ok", "downgrade"));
        var pair = guard.GetProperty("downgrades").EnumerateArray().ShouldHaveSingleItem();
        (pair.GetProperty("provider").GetString(), pair.GetProperty("from").GetString(), pair.GetProperty("to").GetString())
            .ShouldBe(("openai", "gpt-4.1", "gpt-4.1-mini"));

        await octocat.SendJsonAsync(
            HttpMethod.Put, $"/v1/projects/{projectId}/budget", new { monthlyUsd = 100m, policy = "warn", downgrades = pairs }, HttpStatusCode.OK, Ct);

        (await GuardAsync(key)).GetProperty("downgrades").GetArrayLength().ShouldBe(0);
        var stored = await octocat.GetJsonAsync($"/v1/projects/{projectId}/budget", Ct);
        stored.GetProperty("budget").GetProperty("downgrades").GetArrayLength().ShouldBe(1); // kept for later
    }

    [Theory]
    [InlineData("{}", "policy")]
    [InlineData("""{"policy":"stop","dailyUsd":5}""", "policy")]
    [InlineData("""{"policy":"warn"}""", "monthlyUsd")]
    [InlineData("""{"policy":"warn","dailyUsd":0}""", "dailyUsd")]
    [InlineData("""{"policy":"warn","monthlyUsd":10.005}""", "monthlyUsd")]
    [InlineData("""{"policy":"warn","monthlyUsd":1000000.01}""", "monthlyUsd")]
    [InlineData("""{"policy":"downgrade","dailyUsd":5}""", "downgrades")]
    [InlineData("""{"policy":"downgrade","dailyUsd":5,"downgrades":[{"provider":"openai","from":"gpt-4.1","to":"gpt-4.1"}]}""", "downgrades")]
    [InlineData("""{"policy":"downgrade","dailyUsd":5,"downgrades":[{"provider":"OpenAI","from":"gpt-4.1","to":"gpt-4.1-mini"}]}""", "downgrades")]
    [InlineData("""{"policy":"downgrade","dailyUsd":5,"downgrades":[{"provider":"openai","from":"gpt 4.1","to":"gpt-4.1-mini"}]}""", "downgrades")]
    public async Task Budget_RejectsInvalidSettings(string json, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await octocat.SendJsonAsync(
            HttpMethod.Put, $"/v1/projects/{projectId}/budget", JsonDocument.Parse(json).RootElement, HttpStatusCode.BadRequest, Ct);

        problem.GetProperty("code").GetString().ShouldBe("validation_failed");
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(problem.GetRawText());
        (await _host.WithDatabaseAsync(db => db.Budgets.CountAsync(Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task Members_ReadTheBudget_OnlyOwnersChangeIt_AndOutsidersSeeNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        var path = $"/v1/projects/{projectId}/budget";
        var body = new { monthlyUsd = 50m, policy = "warn" };
        await octocat.SendJsonAsync(HttpMethod.Put, path, body, HttpStatusCode.OK, Ct);

        (await mona.GetJsonAsync(path, Ct)).GetProperty("budget").GetProperty("monthlyUsd").GetDecimal().ShouldBe(50m);
        (await mona.SendJsonAsync(HttpMethod.Put, path, body, HttpStatusCode.Forbidden, Ct)).GetProperty("code").GetString().ShouldBe("forbidden");
        await mona.SendJsonAsync(HttpMethod.Delete, path, null, HttpStatusCode.Forbidden, Ct);

        using (var response = await hubot.GetAsync(path, Ct))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        await hubot.SendJsonAsync(HttpMethod.Put, path, body, HttpStatusCode.NotFound, Ct);
        await hubot.SendJsonAsync(HttpMethod.Delete, path, null, HttpStatusCode.NotFound, Ct);
        (await _host.WithDatabaseAsync(db => db.Budgets.CountAsync(Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task Worker_RefreshesEveryGuardState_FromNewSpend()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var key = (await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "sdk" }, HttpStatusCode.Created, Ct))
            .GetProperty("key").GetString()!;
        await SeedWeekAsync(projectId);
        await octocat.SendJsonAsync(HttpMethod.Put, $"/v1/projects/{projectId}/budget", new { dailyUsd = 50m, policy = "warn" }, HttpStatusCode.OK, Ct);
        (await GuardAsync(key)).GetProperty("state").GetString().ShouldBe("ok");

        await InsertCostAsync(projectId, Now.AddMinutes(-5), 60m); // a runaway loop
        var refreshed = 0;
        await _host.WithServicesAsync(async services => refreshed = await services.GetRequiredService<BudgetGuard>().RefreshAllAsync(Ct));

        refreshed.ShouldBe(1);
        var guard = await GuardAsync(key);
        (guard.GetProperty("state").GetString(), guard.GetProperty("period").GetString()).ShouldBe(("exceeded", "day"));
        guard.GetProperty("spentUsd").GetDecimal().ShouldBe(66m);
        await _host.WithServicesAsync(async services =>
        {
            var ttl = await services.GetRequiredService<IConnectionMultiplexer>().GetDatabase()
                .KeyTimeToLiveAsync(services.GetRequiredService<RedisKeys>().Guard(projectId));
            ttl.ShouldNotBeNull();
            ttl.Value.ShouldBeLessThanOrEqualTo(GuardStateCache.TimeToLive);
        });
    }

    [Fact]
    public async Task Guard_NeedsAProjectKey()
    {
        using var anonymous = await _host.Browser().GetAsync("/v1/guard", Ct);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var wrong = await GuardResponseAsync("pk_notakey_0000000000000000000000000000");
        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// Seven days at $2 an hour from 09:00 to 16:59 ($16 a day), and today's first
    /// three working hours: $6 by noon.
    /// </summary>
    private async Task SeedWeekAsync(Guid projectId)
    {
        for (var day = Today.AddDays(-7); day <= Today; day = day.AddDays(1))
        {
            for (var hour = 9; hour < 17 && day.AddHours(hour) < Now; hour++)
            {
                await InsertCostAsync(projectId, day.AddHours(hour).AddMinutes(17), 2m);
            }
        }
    }

    private Task<int> InsertCostAsync(Guid projectId, DateTimeOffset minute, decimal costUsd) =>
        _host.WithDatabaseAsync(db => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO rollups_minute (project_id, bucket, provider, model, calls, errors, input_tokens, output_tokens, cost_usd, duration_ms_sum, latency_histogram)
            VALUES ({projectId}, {minute}, 'openai', 'gpt-4.1', 1, 0, 1000, 100, {costUsd}, 800, ARRAY[]::integer[])
            ON CONFLICT (project_id, bucket, provider, model) DO UPDATE SET cost_usd = rollups_minute.cost_usd + EXCLUDED.cost_usd
            """,
            Ct));

    private async Task<JsonElement> GuardAsync(string key)
    {
        using var response = await GuardResponseAsync(key);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<HttpResponseMessage> GuardResponseAsync(string key)
    {
        using var client = _host.App.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/guard");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return await client.SendAsync(request, Ct);
    }
}
