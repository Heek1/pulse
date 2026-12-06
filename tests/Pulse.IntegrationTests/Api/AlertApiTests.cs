using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Data.Alerts;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Alerts (decision 0028): owners create, change, remove and test rules, each
/// change audited and each secret shown once; members read without the webhook's
/// path; outsiders see nothing.
/// </summary>
public sealed class AlertApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string WebhookUrl = "https://hooks.example.com/services/T000/B000/a-token-in-the-path";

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

    private static object Rule(
        string name = "Checkout errors",
        string metric = "error_rate",
        string comparison = "above",
        double threshold = 3,
        int windowMinutes = 10,
        string webhookUrl = WebhookUrl,
        bool? enabled = null) => new { name, metric, comparison, threshold, windowMinutes, webhookUrl, enabled };

    [Fact]
    public async Task AnOwnersNewRule_ShowsItsSecretOnce_StoresItEncrypted_AndIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);

        var created = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/alerts", Rule(), HttpStatusCode.Created, Ct);

        var secret = created.GetProperty("secret").GetString()!;
        secret.ShouldStartWith("pulse_whsec_");
        var rule = created.GetProperty("rule");
        var ruleId = rule.GetProperty("id").GetGuid();
        (rule.GetProperty("name").GetString(), rule.GetProperty("metric").GetString(), rule.GetProperty("comparison").GetString())
            .ShouldBe(("Checkout errors", "error_rate", "above"));
        (rule.GetProperty("threshold").GetDouble(), rule.GetProperty("windowMinutes").GetInt32()).ShouldBe((3.0, 10));
        (rule.GetProperty("webhookUrl").GetString(), rule.GetProperty("webhookHost").GetString()).ShouldBe((WebhookUrl, "hooks.example.com"));
        (rule.GetProperty("enabled").GetBoolean(), rule.GetProperty("state").GetString()).ShouldBe((true, "ok"));
        rule.GetProperty("lastValue").ValueKind.ShouldBe(JsonValueKind.Null);
        rule.GetProperty("createdAt").GetDateTimeOffset().ShouldBe(Now);

        var listed = await octocat.GetJsonAsync($"/v1/projects/{projectId}/alerts", Ct);
        listed.GetProperty("rules").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid().ShouldBe(ruleId);
        listed.GetProperty("maxRules").GetInt32().ShouldBe(20);
        listed.GetRawText().ShouldNotContain(secret);

        var stored = await _host.WithDatabaseAsync(db => db.AlertRules.Select(r => r.SecretProtected).SingleAsync(Ct));
        stored.ShouldNotContain(secret);
        await _host.WithServicesAsync(services =>
        {
            services.GetRequiredService<AlertSecrets>().TryUnprotect(stored, out var unprotected).ShouldBeTrue();
            unprotected.ShouldBe(secret);
            return Task.CompletedTask;
        });

        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct)).GetProperty("items")[0];
        entry.GetProperty("action").GetString().ShouldBe("alert.created");
        entry.GetProperty("subject").GetString().ShouldBe(ruleId.ToString());
        entry.GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(new Dictionary<string, string>
        {
            ["comparison"] = "above",
            ["enabled"] = "true",
            ["metric"] = "error_rate",
            ["name"] = "Checkout errors",
            ["threshold"] = "3",
            ["webhookHost"] = "hooks.example.com",
            ["windowMinutes"] = "10",
        });
    }

    [Fact]
    public async Task Members_ReadRulesWithoutTheWebhookPath_OnlyOwnersChangeThem_AndOutsidersSeeNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        var path = $"/v1/projects/{projectId}/alerts";
        var ruleId = (await octocat.SendJsonAsync(HttpMethod.Post, path, Rule(), HttpStatusCode.Created, Ct)).GetProperty("rule").GetProperty("id").GetGuid();

        var seen = (await mona.GetJsonAsync(path, Ct)).GetProperty("rules")[0];
        seen.GetProperty("webhookUrl").ValueKind.ShouldBe(JsonValueKind.Null);
        seen.GetProperty("webhookHost").GetString().ShouldBe("hooks.example.com");

        foreach (var (method, route, body) in Changes(path, ruleId))
        {
            (await mona.SendJsonAsync(method, route, body, HttpStatusCode.Forbidden, Ct)).GetProperty("code").GetString().ShouldBe("forbidden");
            await hubot.SendJsonAsync(method, route, body, HttpStatusCode.NotFound, Ct);
        }

        using (var response = await hubot.GetAsync(path, Ct))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        (await _host.WithDatabaseAsync(db => db.AlertDeliveries.CountAsync(Ct))).ShouldBe(0);
        (await octocat.GetJsonAsync(path, Ct)).GetProperty("rules")[0].GetProperty("name").GetString().ShouldBe("Checkout errors");
    }

    [Theory]
    [InlineData("""{"metric":"error_rate","comparison":"above","threshold":3,"windowMinutes":10,"webhookUrl":"https://hooks.example.com/p"}""", "name")]
    [InlineData("""{"name":"  ","metric":"error_rate","comparison":"above","threshold":3,"windowMinutes":10,"webhookUrl":"https://hooks.example.com/p"}""", "name")]
    [InlineData("""{"name":"A","metric":"errors","comparison":"above","threshold":3,"windowMinutes":10,"webhookUrl":"https://hooks.example.com/p"}""", "metric")]
    [InlineData("""{"name":"A","metric":"error_rate","comparison":"over","threshold":3,"windowMinutes":10,"webhookUrl":"https://hooks.example.com/p"}""", "comparison")]
    [InlineData("""{"name":"A","metric":"error_rate","comparison":"above","windowMinutes":10,"webhookUrl":"https://hooks.example.com/p"}""", "threshold")]
    [InlineData("""{"name":"A","metric":"error_rate","comparison":"above","threshold":101,"windowMinutes":10,"webhookUrl":"https://hooks.example.com/p"}""", "threshold")]
    [InlineData("""{"name":"A","metric":"calls","comparison":"below","threshold":2.5,"windowMinutes":10,"webhookUrl":"https://hooks.example.com/p"}""", "threshold")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":0,"webhookUrl":"https://hooks.example.com/p"}""", "windowMinutes")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":1441,"webhookUrl":"https://hooks.example.com/p"}""", "windowMinutes")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":60}""", "webhookUrl")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":60,"webhookUrl":"http://hooks.example.com/p"}""", "webhookUrl")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":60,"webhookUrl":"https://169.254.169.254/latest/meta-data"}""", "webhookUrl")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":60,"webhookUrl":"https://10.0.0.5/hook"}""", "webhookUrl")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":60,"webhookUrl":"https://localhost/hook"}""", "webhookUrl")]
    [InlineData("""{"name":"A","metric":"cost","comparison":"above","threshold":5,"windowMinutes":60,"webhookUrl":"https://user:pw@hooks.example.com/p"}""", "webhookUrl")]
    public async Task Rules_RejectInvalidSettings(string json, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/projects/{projectId}/alerts", JsonDocument.Parse(json).RootElement, HttpStatusCode.BadRequest, Ct);

        problem.GetProperty("code").GetString().ShouldBe("validation_failed");
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(problem.GetRawText());
        (await _host.WithDatabaseAsync(db => db.AlertRules.CountAsync(Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task AProject_HoldsAtMostTwentyRules()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/alerts";
        for (var i = 1; i <= 20; i++)
        {
            await octocat.SendJsonAsync(HttpMethod.Post, path, Rule(name: $"Rule {i}"), HttpStatusCode.Created, Ct);
        }

        var problem = await octocat.SendJsonAsync(HttpMethod.Post, path, Rule(name: "Rule 21"), HttpStatusCode.Conflict, Ct);

        problem.GetProperty("code").GetString().ShouldBe("limit_reached");
        (await octocat.GetJsonAsync(path, Ct)).GetProperty("rules").GetArrayLength().ShouldBe(20);
    }

    [Fact]
    public async Task TurningOffAFiringRule_ClosesItsEvent_AndQueuesTheResolvedWebhook()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/alerts";
        var noTraffic = Rule(name: "No traffic", metric: "calls", comparison: "below", threshold: 1);
        var ruleId = (await octocat.SendJsonAsync(HttpMethod.Post, path, noTraffic, HttpStatusCode.Created, Ct)).GetProperty("rule").GetProperty("id").GetGuid();
        await _host.WithServicesAsync(async services => (await services.GetRequiredService<AlertEvaluator>().RunAsync(Ct)).ShouldBe(1));

        var firing = await octocat.GetJsonAsync(path, Ct);
        var firingRule = firing.GetProperty("rules")[0];
        (firingRule.GetProperty("state").GetString(), firingRule.GetProperty("lastValue").GetDouble()).ShouldBe(("firing", 0.0));
        firing.GetProperty("events").EnumerateArray().ShouldHaveSingleItem().GetProperty("resolvedAt").ValueKind.ShouldBe(JsonValueKind.Null);

        // A new path for the webhook alone leaves the alert firing.
        var moved = Rule(name: "No traffic", metric: "calls", comparison: "below", threshold: 1, webhookUrl: "https://hooks.example.com/other");
        (await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{ruleId}", moved, HttpStatusCode.OK, Ct)).GetProperty("state").GetString().ShouldBe("firing");

        _host.Time.Advance(TimeSpan.FromMinutes(3));
        var off = Rule(name: "No traffic", metric: "calls", comparison: "below", threshold: 1, webhookUrl: "https://hooks.example.com/other", enabled: false);
        var saved = await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{ruleId}", off, HttpStatusCode.OK, Ct);

        (saved.GetProperty("enabled").GetBoolean(), saved.GetProperty("state").GetString()).ShouldBe((false, "ok"));
        saved.GetProperty("stateSince").GetDateTimeOffset().ShouldBe(Now);
        saved.GetProperty("evaluatedAt").ValueKind.ShouldBe(JsonValueKind.Null);
        var after = await octocat.GetJsonAsync(path, Ct);
        var closed = after.GetProperty("events").EnumerateArray().ShouldHaveSingleItem();
        closed.GetProperty("resolvedAt").GetDateTimeOffset().ShouldBe(Now);
        closed.GetProperty("resolvedValue").ValueKind.ShouldBe(JsonValueKind.Null);
        after.GetProperty("deliveries").EnumerateArray().Select(d => d.GetProperty("kind").GetString()).ShouldBe(["resolved", "firing"]);
        var body = await _host.WithDatabaseAsync(db => db.AlertDeliveries.Where(d => d.Kind == "resolved").Select(d => d.Body).SingleAsync(Ct));
        JsonDocument.Parse(body).RootElement.GetProperty("text").GetString()
            .ShouldBe("No traffic resolved in Default: calls below 1 call over the last 10 minutes no longer holds.");

        // Turned off, it is not evaluated again.
        _host.Time.Advance(TimeSpan.FromMinutes(1));
        await _host.WithServicesAsync(async services => (await services.GetRequiredService<AlertEvaluator>().RunAsync(Ct)).ShouldBe(0));

        var entries = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=2", Ct)).GetProperty("items");
        entries[0].GetProperty("action").GetString().ShouldBe("alert.updated");
        entries[0].GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(new Dictionary<string, string>
        {
            ["enabled"] = "false",
            ["name"] = "No traffic",
        });
        entries[1].GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(new Dictionary<string, string>
        {
            ["name"] = "No traffic",
            ["webhookHost"] = "hooks.example.com",
        });
    }

    [Fact]
    public async Task SavingTheSameSettings_ChangesNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/alerts";
        var ruleId = (await octocat.SendJsonAsync(HttpMethod.Post, path, Rule(), HttpStatusCode.Created, Ct)).GetProperty("rule").GetProperty("id").GetGuid();
        _host.Time.Advance(TimeSpan.FromMinutes(1));

        var saved = await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/{ruleId}", Rule(), HttpStatusCode.OK, Ct);

        saved.GetProperty("updatedAt").GetDateTimeOffset().ShouldBe(Now.AddMinutes(-1));
        var entries = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct)).GetProperty("items");
        entries[0].GetProperty("action").GetString().ShouldBe("alert.created");
    }

    [Fact]
    public async Task RotatingTheSecret_ReplacesIt_AndIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/alerts";
        var created = await octocat.SendJsonAsync(HttpMethod.Post, path, Rule(), HttpStatusCode.Created, Ct);
        var ruleId = created.GetProperty("rule").GetProperty("id").GetGuid();

        var rotated = await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{ruleId}/secret", null, HttpStatusCode.OK, Ct);

        var secret = rotated.GetProperty("secret").GetString()!;
        secret.ShouldStartWith("pulse_whsec_");
        secret.ShouldNotBe(created.GetProperty("secret").GetString());
        var stored = await _host.WithDatabaseAsync(db => db.AlertRules.Select(r => r.SecretProtected).SingleAsync(Ct));
        await _host.WithServicesAsync(services =>
        {
            services.GetRequiredService<AlertSecrets>().TryUnprotect(stored, out var unprotected).ShouldBeTrue();
            unprotected.ShouldBe(secret);
            return Task.CompletedTask;
        });
        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=1", Ct)).GetProperty("items")[0];
        (entry.GetProperty("action").GetString(), entry.GetProperty("subject").GetString()).ShouldBe(("alert.secret_rotated", ruleId.ToString()));
    }

    [Fact]
    public async Task ATest_IsQueuedForTheWorkers_AtMostFiveAnHourPerRule()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/alerts";
        var ruleId = (await octocat.SendJsonAsync(HttpMethod.Post, path, Rule(), HttpStatusCode.Created, Ct)).GetProperty("rule").GetProperty("id").GetGuid();

        var queued = await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{ruleId}/test", null, HttpStatusCode.Accepted, Ct);
        for (var i = 2; i <= 5; i++)
        {
            await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{ruleId}/test", null, HttpStatusCode.Accepted, Ct);
        }

        (await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{ruleId}/test", null, HttpStatusCode.TooManyRequests, Ct))
            .GetProperty("code").GetString().ShouldBe("rate_limited");

        var delivery = (await octocat.GetJsonAsync(path, Ct)).GetProperty("deliveries").EnumerateArray()
            .Single(d => d.GetProperty("id").GetGuid() == queued.GetProperty("deliveryId").GetGuid());
        (delivery.GetProperty("kind").GetString(), delivery.GetProperty("status").GetString(), delivery.GetProperty("attempts").GetInt32())
            .ShouldBe(("test", "pending", 0));
        var body = await _host.WithDatabaseAsync(db => db.AlertDeliveries.Select(d => d.Body).FirstAsync(Ct));
        var payload = JsonDocument.Parse(body).RootElement;
        payload.GetProperty("type").GetString().ShouldBe("alert.test");
        payload.GetProperty("text").GetString().ShouldBe("Test from Pulse for Checkout errors in Default: error rate above 3% over the last 10 minutes.");

        _host.Time.Advance(TimeSpan.FromHours(1));
        await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{ruleId}/test", null, HttpStatusCode.Accepted, Ct);
    }

    [Fact]
    public async Task Removing_DeletesTheRuleWithItsHistory_AndIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/alerts";
        var ruleId = (await octocat.SendJsonAsync(HttpMethod.Post, path, Rule(), HttpStatusCode.Created, Ct)).GetProperty("rule").GetProperty("id").GetGuid();
        await octocat.SendJsonAsync(HttpMethod.Post, $"{path}/{ruleId}/test", null, HttpStatusCode.Accepted, Ct);

        await octocat.SendJsonAsync(HttpMethod.Delete, $"{path}/{ruleId}", null, HttpStatusCode.NoContent, Ct);
        await octocat.SendJsonAsync(HttpMethod.Delete, $"{path}/{ruleId}", null, HttpStatusCode.NoContent, Ct); // already gone

        var listed = await octocat.GetJsonAsync(path, Ct);
        (listed.GetProperty("rules").GetArrayLength(), listed.GetProperty("deliveries").GetArrayLength()).ShouldBe((0, 0));
        var entries = (await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=2", Ct)).GetProperty("items");
        entries.EnumerateArray().Select(e => e.GetProperty("action").GetString()).ShouldBe(["alert.removed", "alert.created"]);
        foreach (var (method, route, body) in Changes(path, ruleId).Where(change => change.Path != path && change.Method != HttpMethod.Delete))
        {
            await octocat.SendJsonAsync(method, route, body, HttpStatusCode.NotFound, Ct);
        }
    }

    private static IEnumerable<(HttpMethod Method, string Path, object? Body)> Changes(string path, Guid ruleId) =>
    [
        (HttpMethod.Post, path, Rule(name: "Another")),
        (HttpMethod.Put, $"{path}/{ruleId}", Rule(name: "Renamed")),
        (HttpMethod.Post, $"{path}/{ruleId}/secret", null),
        (HttpMethod.Post, $"{path}/{ruleId}/test", null),
        (HttpMethod.Delete, $"{path}/{ruleId}", null),
    ];
}
