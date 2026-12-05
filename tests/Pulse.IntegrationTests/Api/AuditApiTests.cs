using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Audit;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Tenancy;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// The audit log (decision 0024): every administrative change is chained in its
/// organisation's log in the same transaction, members can read and verify it,
/// and an edit to the stored log shows at the first broken link.
/// </summary>
public sealed class AuditApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private DashboardHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task AdminChanges_AreChainedInOrder_AndTheChainIsIntact()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        await _host.SignInAsync(2, "mona", Ct);
        var (organizationId, defaultProjectId) = await octocat.PersonalAsync(Ct);

        var project = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", new { name = "Checkout" }, HttpStatusCode.Created, Ct);
        var projectId = project.GetProperty("id").GetGuid();
        await octocat.SendJsonAsync(HttpMethod.Patch, $"/v1/projects/{projectId}", new { name = "Checkout API", retentionDays = 7 }, HttpStatusCode.OK, Ct);
        await octocat.SendJsonAsync(HttpMethod.Patch, $"/v1/projects/{projectId}", new { name = "Checkout API" }, HttpStatusCode.OK, Ct); // no change
        var key = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "production" }, HttpStatusCode.Created, Ct);
        var keyId = key.GetProperty("id").GetGuid();
        await octocat.SendJsonAsync(HttpMethod.Delete, $"/v1/projects/{projectId}/keys/{keyId}", null, HttpStatusCode.NoContent, Ct);
        await octocat.SendJsonAsync(HttpMethod.Delete, $"/v1/projects/{projectId}/keys/{keyId}", null, HttpStatusCode.NoContent, Ct); // already revoked
        var mona = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        var monaId = mona.GetProperty("userId").GetGuid();
        await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Conflict, Ct); // refused
        await octocat.SendJsonAsync(
            HttpMethod.Patch, $"/v1/organizations/{organizationId}/members/{monaId}", new { role = "owner" }, HttpStatusCode.OK, Ct);
        await octocat.SendJsonAsync(HttpMethod.Delete, $"/v1/organizations/{organizationId}/members/{monaId}", null, HttpStatusCode.NoContent, Ct);
        await octocat.SendJsonAsync(HttpMethod.Patch, $"/v1/organizations/{organizationId}", new { name = "Octo" }, HttpStatusCode.OK, Ct);

        var page = await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit", Ct);
        var items = page.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("action").GetString()).ShouldBe(
        [
            "organization.renamed",
            "member.removed",
            "member.role_changed",
            "member.added",
            "key.revoked",
            "key.created",
            "project.updated",
            "project.created",
            "project.created", // the default project, at sign-up
            "organization.created",
        ]);
        items.Select(i => i.GetProperty("seq").GetInt64()).ShouldBe([10, 9, 8, 7, 6, 5, 4, 3, 2, 1]);
        items.ShouldAllBe(i => i.GetProperty("actor").GetProperty("login").GetString() == "octocat");
        page.GetProperty("nextBefore").ValueKind.ShouldBe(JsonValueKind.Null);

        Details(items[0]).ShouldBe(new Dictionary<string, string> { ["name"] = "Octo", ["previousName"] = "octocat" });
        items[3].GetProperty("subject").GetString().ShouldBe(monaId.ToString());
        Details(items[3]).ShouldBe(new Dictionary<string, string> { ["login"] = "mona", ["role"] = "member" });
        Details(items[2]).ShouldBe(new Dictionary<string, string> { ["login"] = "mona", ["role"] = "owner" });
        items[5].GetProperty("projectId").GetGuid().ShouldBe(projectId);
        items[5].GetProperty("subject").GetString().ShouldBe(keyId.ToString());
        Details(items[5]).ShouldBe(new Dictionary<string, string> { ["name"] = "production", ["prefix"] = key.GetProperty("prefix").GetString()! });
        Details(items[6]).ShouldBe(new Dictionary<string, string> { ["name"] = "Checkout API", ["retentionDays"] = "7" });
        items[8].GetProperty("projectId").GetGuid().ShouldBe(defaultProjectId);
        Details(items[8]).ShouldBe(new Dictionary<string, string> { ["name"] = "Default", ["retentionDays"] = "30", ["slug"] = "default" });
        Details(items[9]).ShouldBe(new Dictionary<string, string> { ["name"] = "octocat" });
        items.ShouldAllBe(i => !i.GetRawText().Contains(key.GetProperty("key").GetString()!)); // never the key itself

        var check = await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit/verify", Ct);
        check.GetProperty("intact").GetBoolean().ShouldBeTrue();
        check.GetProperty("entries").GetInt64().ShouldBe(10);
        check.GetProperty("head").GetProperty("seq").GetInt64().ShouldBe(10);
        check.GetProperty("head").GetProperty("hash").GetString().ShouldBe(items[0].GetProperty("hash").GetString());
        check.GetProperty("broken").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Members_ReadAndVerifyTheLogInPages_AndOutsidersSeeNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var eve = await _host.SignInAsync(3, "eve", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        for (var i = 0; i < 3; i++)
        {
            await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = $"key {i}" }, HttpStatusCode.Created, Ct);
        }

        var first = await mona.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=4", Ct);
        Seqs(first).ShouldBe([6, 5, 4, 3]);
        first.GetProperty("nextBefore").GetInt64().ShouldBe(3);
        var second = await mona.GetJsonAsync($"/v1/organizations/{organizationId}/audit?limit=4&before=3", Ct);
        Seqs(second).ShouldBe([2, 1]);
        second.GetProperty("nextBefore").ValueKind.ShouldBe(JsonValueKind.Null);
        (await mona.GetJsonAsync($"/v1/organizations/{organizationId}/audit/verify", Ct)).GetProperty("intact").GetBoolean().ShouldBeTrue();

        foreach (var path in new[] { $"/v1/organizations/{organizationId}/audit", $"/v1/organizations/{organizationId}/audit/verify" })
        {
            using var response = await eve.GetAsync(path, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
        }

        foreach (var query in new[] { "limit=0", "limit=101", "limit=x", "before=0", "before=-1", "before=1&before=2" })
        {
            using var response = await mona.GetAsync($"/v1/organizations/{organizationId}/audit?{query}", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, query);
        }
    }

    [Theory]
    [InlineData("changed", 3, "changed", 2)]
    [InlineData("rewritten", 4, "unlinked", 3)]
    [InlineData("removed", 3, "missing", 2)]
    [InlineData("newest removed", 5, "missing", 4)]
    [InlineData("head moved back", 5, "head", 5)]
    public async Task EditingTheStoredLog_ShowsAtTheFirstBrokenLink(string tampering, long seq, string reason, long intactEntries)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        for (var i = 0; i < 3; i++)
        {
            await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = $"key {i}" }, HttpStatusCode.Created, Ct);
        }

        await _host.WithDatabaseAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE audit_entries DISABLE TRIGGER audit_entries_append_only", Ct);
            switch (tampering)
            {
                case "changed":
                    var details = AuditChain.Details(new Dictionary<string, string> { ["name"] = "staging" });
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE audit_entries SET details = {details} WHERE organization_id = {organizationId} AND seq = 3", Ct);
                    break;
                case "rewritten":
                    var record = await db.AuditEntries.AsNoTracking().SingleAsync(e => e.OrganizationId == organizationId && e.Seq == 3, Ct);
                    var forged = new AuditEntry(
                        record.OrganizationId, record.Seq, record.OccurredAt, record.ActorId, "mallory", record.Action,
                        record.ProjectId, record.Subject, record.Details, record.PreviousHash, Hash: string.Empty);
                    var hash = AuditChain.HashOf(forged);
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE audit_entries SET actor_login = 'mallory', hash = {hash} WHERE organization_id = {organizationId} AND seq = 3", Ct);
                    break;
                case "removed":
                    await db.Database.ExecuteSqlAsync($"DELETE FROM audit_entries WHERE organization_id = {organizationId} AND seq = 3", Ct);
                    break;
                case "newest removed":
                    await db.Database.ExecuteSqlAsync($"DELETE FROM audit_entries WHERE organization_id = {organizationId} AND seq = 5", Ct);
                    break;
                default:
                    await db.Database.ExecuteSqlAsync($"UPDATE audit_heads SET seq = 4 WHERE organization_id = {organizationId}", Ct);
                    break;
            }

            return await db.Database.ExecuteSqlRawAsync("ALTER TABLE audit_entries ENABLE TRIGGER audit_entries_append_only", Ct);
        });

        var check = await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit/verify", Ct);
        check.GetProperty("intact").GetBoolean().ShouldBeFalse(tampering);
        check.GetProperty("entries").GetInt64().ShouldBe(intactEntries, tampering);
        var broken = check.GetProperty("broken");
        broken.GetProperty("seq").GetInt64().ShouldBe(seq, tampering);
        broken.GetProperty("reason").GetString().ShouldBe(reason, tampering);
        if (reason == "missing")
        {
            broken.GetProperty("entry").ValueKind.ShouldBe(JsonValueKind.Null);
        }
        else
        {
            broken.GetProperty("entry").GetProperty("seq").GetInt64().ShouldBe(seq);
        }
    }

    [Theory]
    [InlineData("UPDATE audit_entries SET action = 'key.created'")]
    [InlineData("DELETE FROM audit_entries")]
    [InlineData("TRUNCATE audit_entries")]
    public async Task TheStoredLog_IsAppendOnly(string sql)
    {
        await _host.SignInAsync(1, "octocat", Ct);

        var refused = await Should.ThrowAsync<PostgresException>(() => _host.WithDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(sql, Ct)));

        refused.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
        (await _host.WithDatabaseAsync(db => db.AuditEntries.CountAsync(Ct))).ShouldBe(2);
    }

    [Fact]
    public async Task ConcurrentChanges_KeepOneChainWithoutGaps()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = $"key {i}" }, HttpStatusCode.Created, Ct)));

        var check = await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/audit/verify", Ct);
        check.GetProperty("intact").GetBoolean().ShouldBeTrue();
        check.GetProperty("entries").GetInt64().ShouldBe(14);
    }

    [Fact]
    public async Task TheCommandLine_IsRecordedWithoutAnActor()
    {
        Guid projectId = default;
        await _host.WithServicesAsync(async services =>
        {
            var db = services.GetRequiredService<PulseDbContext>();
            var audit = services.GetRequiredService<AuditLog>();
            projectId = await new ProjectProvisioner(db, _host.Time, audit).EnsureProjectAsync("demo", Ct);
            await new ProjectProvisioner(db, _host.Time, audit).EnsureProjectAsync("demo", Ct); // exists: nothing new
            await services.GetRequiredService<ApiKeyIssuer>().IssueAsync(projectId, "local", AuditActor.CommandLine, Ct);
        });

        await _host.WithServicesAsync(async services =>
        {
            var db = services.GetRequiredService<PulseDbContext>();
            var audit = services.GetRequiredService<AuditLog>();
            var organizationId = await db.Projects.Where(p => p.Id == projectId).Select(p => p.OrganizationId).SingleAsync(Ct);
            var entries = await audit.ListAsync(organizationId, before: null, limit: 10, Ct);
            entries.Select(e => e.Action).ShouldBe([AuditActions.KeyCreated, AuditActions.ProjectCreated, AuditActions.OrganizationCreated]);
            entries.ShouldAllBe(e => e.ActorId == null && e.ActorLogin == null);
            (await audit.VerifyAsync(organizationId, Ct)).Intact.ShouldBeTrue();
        });
    }

    private static Dictionary<string, string> Details(JsonElement entry) =>
        entry.GetProperty("details").Deserialize<Dictionary<string, string>>()!;

    private static List<long> Seqs(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("seq").GetInt64()).ToList();
}
