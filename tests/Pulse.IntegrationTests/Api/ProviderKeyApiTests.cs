using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Data.Replay;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// A project's own provider keys for Replay (decision 0035): owners set them, they
/// are encrypted at rest and bound to their project, no response carries one, and
/// every change is audited without the key.
/// </summary>
public sealed class ProviderKeyApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private DashboardHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Key-shaped values built at run time, so no literal in the source looks like a secret.</summary>
    private static string Key(string label, string last4) => $"test-{label}-{new string('k', 24)}-{last4}";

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
    public async Task AnOwnersKey_IsStoredEncrypted_NeverReturned_AndEveryChangeIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/provider-keys";
        var first = Key("openai", "a1B2");
        var second = Key("openai", "c3D4");

        var empty = await octocat.GetJsonAsync(path, Ct);
        empty.GetProperty("providers").EnumerateArray().Select(p => p.GetString()).ShouldBe(["openai", "anthropic"]);
        empty.GetProperty("keys").GetArrayLength().ShouldBe(0);

        var saved = await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/openai", new { key = first }, HttpStatusCode.OK, Ct);
        saved.GetRawText().ShouldNotContain(first);
        (saved.GetProperty("provider").GetString(), saved.GetProperty("hint").GetString()).ShouldBe(("openai", "a1B2"));
        saved.GetProperty("updatedAt").GetDateTimeOffset().ShouldBe(_host.Time.GetUtcNow());

        await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/openai", new { key = second }, HttpStatusCode.OK, Ct);
        var listed = await octocat.GetJsonAsync(path, Ct);
        listed.GetRawText().ShouldNotContain(second);
        var key = listed.GetProperty("keys").EnumerateArray().ShouldHaveSingleItem();
        (key.GetProperty("provider").GetString(), key.GetProperty("hint").GetString()).ShouldBe(("openai", "c3D4"));

        await _host.WithServicesAsync(async services =>
        {
            var db = services.GetRequiredService<Pulse.Data.PulseDbContext>();
            var row = await db.ProviderKeys.AsNoTracking().SingleAsync(k => k.ProjectId == projectId, Ct);
            row.KeyProtected.ShouldNotContain(second);
            services.GetRequiredService<ProviderKeyVault>().TryUnprotect(projectId, "openai", row.KeyProtected, out var stored).ShouldBeTrue();
            stored.ShouldBe(second);
        });

        using (var removed = await octocat.SendAsync(HttpMethod.Delete, $"{path}/openai", null, Ct))
        {
            removed.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        using (var again = await octocat.SendAsync(HttpMethod.Delete, $"{path}/openai", null, Ct))
        {
            again.StatusCode.ShouldBe(HttpStatusCode.NoContent); // nothing left to remove, and nothing audited
        }

        (await octocat.GetJsonAsync(path, Ct)).GetProperty("keys").GetArrayLength().ShouldBe(0);
        var log = await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=3", Ct);
        var items = log.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("action").GetString()).ShouldBe(["provider_key.removed", "provider_key.set", "provider_key.set"]);
        items.Select(i => i.GetProperty("details").Deserialize<Dictionary<string, string>>()!.GetValueOrDefault("replaced"))
            .ShouldBe([null, "true", "false"]);
        items.ShouldAllBe(i => i.GetProperty("projectId").GetGuid() == projectId && i.GetProperty("subject").GetString() == "openai");
        log.GetRawText().ShouldNotContain(first);
        log.GetRawText().ShouldNotContain(second);
        // Case-sensitive: the hint is mixed case, and the log's lowercase hex ids and hashes can hold "c3d4".
        log.GetRawText().ShouldNotContain("c3D4", Case.Sensitive);
    }

    [Fact]
    public async Task Members_SeeWhichKeysExist_OnlyOwnersChangeThem_AndOutsidersSeeNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        var path = $"/v1/projects/{projectId}/provider-keys";
        var body = new { key = Key("anthropic", "e5F6") };
        await octocat.SendJsonAsync(HttpMethod.Put, $"{path}/anthropic", body, HttpStatusCode.OK, Ct);

        var seen = (await mona.GetJsonAsync(path, Ct)).GetProperty("keys").EnumerateArray().ShouldHaveSingleItem();
        seen.GetProperty("hint").GetString().ShouldBe("e5F6");
        (await mona.SendJsonAsync(HttpMethod.Put, $"{path}/anthropic", body, HttpStatusCode.Forbidden, Ct)).GetProperty("code").GetString().ShouldBe("forbidden");
        await mona.SendJsonAsync(HttpMethod.Delete, $"{path}/anthropic", null, HttpStatusCode.Forbidden, Ct);

        using (var response = await hubot.GetAsync(path, Ct))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        await hubot.SendJsonAsync(HttpMethod.Put, $"{path}/anthropic", body, HttpStatusCode.NotFound, Ct);
        await hubot.SendJsonAsync(HttpMethod.Delete, $"{path}/anthropic", null, HttpStatusCode.NotFound, Ct);
        (await _host.WithDatabaseAsync(db => db.ProviderKeys.CountAsync(Ct))).ShouldBe(1);
    }

    [Theory]
    [InlineData("openai", "{}", "key")]
    [InlineData("openai", """{"key":"too-short"}""", "key")]
    [InlineData("openai", """{"key":"test-key with a space inside it"}""", "key")]
    [InlineData("anthropic", """{"key":"test-key-with-a-line-break\n"}""", "key")]
    [InlineData("google", """{"key":"test-key-for-a-provider-replay-does-not-call"}""", "provider")]
    [InlineData("OpenAI", """{"key":"test-key-for-a-provider-name-in-the-wrong-case"}""", "provider")]
    public async Task Save_RejectsInvalidKeysAndUnknownProviders(string provider, string json, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var problem = await octocat.SendJsonAsync(
            HttpMethod.Put, $"/v1/projects/{projectId}/provider-keys/{provider}", JsonDocument.Parse(json).RootElement, HttpStatusCode.BadRequest, Ct);

        problem.GetProperty("code").GetString().ShouldBe("validation_failed");
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(problem.GetRawText());
        (await _host.WithDatabaseAsync(db => db.ProviderKeys.CountAsync(Ct))).ShouldBe(0);
    }
}
