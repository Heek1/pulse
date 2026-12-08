extern alias api;

using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Retention;
using Pulse.Core.Tenancy;
using Pulse.Data.ApiKeys;
using Pulse.Data.Entities;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;
using ProjectEndpoints = api::Pulse.Api.Management.ProjectEndpoints;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Organisations, members, projects and API keys through the dashboard API:
/// members read, owners change, everyone else sees nothing.
/// </summary>
public sealed class ManagementApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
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
    public async Task AnOwner_CreatesAProjectAndAKeyThatIsShownOnceAndWorks()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);

        var project = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", new { name = "Checkout Service v2!" }, HttpStatusCode.Created, Ct);
        project.GetProperty("slug").GetString().ShouldBe("checkout-service-v2");
        project.GetProperty("retentionDays").GetInt32().ShouldBe(RetentionPolicy.DefaultDays);
        project.GetProperty("organizationId").GetGuid().ShouldBe(organizationId);
        var projectId = project.GetProperty("id").GetGuid();

        var created = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "production" }, HttpStatusCode.Created, Ct);
        var key = created.GetProperty("key").GetString()!;
        key.ShouldStartWith("pk_");
        var prefix = created.GetProperty("prefix").GetString()!;

        var listed = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/keys", Ct)).EnumerateArray().ShouldHaveSingleItem();
        listed.GetProperty("prefix").GetString().ShouldBe(prefix);
        listed.GetProperty("name").GetString().ShouldBe("production");
        listed.TryGetProperty("key", out _).ShouldBeFalse();
        listed.GetRawText().ShouldNotContain(key[(prefix.Length + 4)..]); // no secret part
        listed.GetProperty("revokedAt").ValueKind.ShouldBe(JsonValueKind.Null);

        var authentication = await AuthenticateAsync(key);
        authentication.Succeeded.ShouldBeTrue();
        authentication.Principal!.ProjectId.ShouldBe(projectId);

        var projects = await octocat.GetJsonAsync($"/v1/organizations/{organizationId}/projects", Ct);
        projects.EnumerateArray().Select(p => p.GetProperty("slug").GetString()).ShouldBe(["checkout-service-v2", "default"]);
        (await octocat.GetJsonAsync($"/v1/projects/{projectId}", Ct)).GetProperty("name").GetString().ShouldBe("Checkout Service v2!");
    }

    [Fact]
    public async Task RevokingAKey_StopsItAtOnceAndIsIdempotent()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var created = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "ci" }, HttpStatusCode.Created, Ct);
        var keyId = created.GetProperty("id").GetGuid();
        (await AuthenticateAsync(created.GetProperty("key").GetString()!)).Succeeded.ShouldBeTrue();

        await octocat.SendJsonAsync(HttpMethod.Delete, $"/v1/projects/{projectId}/keys/{keyId}", null, HttpStatusCode.NoContent, Ct);
        await octocat.SendJsonAsync(HttpMethod.Delete, $"/v1/projects/{projectId}/keys/{keyId}", null, HttpStatusCode.NoContent, Ct);

        var listed = (await octocat.GetJsonAsync($"/v1/projects/{projectId}/keys", Ct)).EnumerateArray().ShouldHaveSingleItem();
        listed.GetProperty("revokedAt").GetDateTimeOffset().ShouldBe(_host.Time.GetUtcNow());
        // No waiting for the cached verification to expire (decision 0037).
        (await AuthenticateAsync(created.GetProperty("key").GetString()!)).Status.ShouldBe(ApiKeyAuthenticationStatus.Revoked);

        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Delete, $"/v1/projects/{projectId}/keys/{Guid.CreateVersion7()}", null, Ct),
            HttpStatusCode.NotFound,
            "not_found");
    }

    [Fact]
    public async Task ARevocationAnnouncedByAnotherInstance_StopsTheKeyHereAtOnce()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var created = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "ci" }, HttpStatusCode.Created, Ct);
        var key = created.GetProperty("key").GetString()!;
        var keyId = created.GetProperty("id").GetGuid();
        (await AuthenticateAsync(key)).Succeeded.ShouldBeTrue(); // cached here

        // Another API instance revokes it: the database changes, and the news arrives on the channel.
        await _host.WithDatabaseAsync(db => db.ApiKeys.Where(k => k.Id == keyId)
            .ExecuteUpdateAsync(set => set.SetProperty(k => k.RevokedAt, _host.Time.GetUtcNow()), Ct));
        (await AuthenticateAsync(key)).Succeeded.ShouldBeTrue(); // nothing announced yet

        ApiKeyAuthentication result = null!;
        await _host.WithServicesAsync(async services =>
        {
            var channel = services.GetRequiredService<RedisKeys>().KeyRevocationChannel;
            var publisher = services.GetRequiredService<IConnectionMultiplexer>().GetSubscriber();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            do
            {
                // Repeated until heard: the listener may still be subscribing.
                await publisher.PublishAsync(channel, KeyRevocation.Key(keyId).ToString());
                await Task.Delay(50, Ct);
                result = await services.GetRequiredService<ApiKeyAuthenticator>().AuthenticateAsync(key, Ct);
            }
            while (result.Succeeded && DateTimeOffset.UtcNow < deadline);
        });

        result.Status.ShouldBe(ApiKeyAuthenticationStatus.Revoked);
    }

    [Fact]
    public async Task DeletingAProject_TakesItsSlug_StopsItsKeysAtOnce_AndIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var acme = await octocat.SendJsonAsync(HttpMethod.Post, "/v1/organizations", new { name = "Acme" }, HttpStatusCode.Created, Ct);
        var acmeId = acme.GetProperty("id").GetGuid();
        var project = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{acmeId}/projects", new { name = "Web" }, HttpStatusCode.Created, Ct);
        var projectId = project.GetProperty("id").GetGuid();
        var kept = (await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{acmeId}/projects", new { name = "Mobile" }, HttpStatusCode.Created, Ct))
            .GetProperty("id").GetGuid();
        var key = (await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "web" }, HttpStatusCode.Created, Ct))
            .GetProperty("key").GetString()!;
        var keptKey = (await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{kept}/keys", new { name = "mobile" }, HttpStatusCode.Created, Ct))
            .GetProperty("key").GetString()!;
        (await AuthenticateAsync(key)).Succeeded.ShouldBeTrue(); // cached

        foreach (var path in new[] { $"/v1/projects/{projectId}", $"/v1/projects/{projectId}?confirm=Web", $"/v1/projects/{projectId}?confirm=mobile" })
        {
            var problem = await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Delete, path, null, Ct), HttpStatusCode.BadRequest, "validation_failed");
            problem.GetProperty("errors").TryGetProperty("confirm", out _).ShouldBeTrue();
        }

        await octocat.SendJsonAsync(HttpMethod.Delete, $"/v1/projects/{projectId}?confirm=web", null, HttpStatusCode.NoContent, Ct);

        (await AuthenticateAsync(key)).Status.ShouldBe(ApiKeyAuthenticationStatus.Unknown); // gone, without waiting for the cache
        (await AuthenticateAsync(keptKey)).Succeeded.ShouldBeTrue();
        await ShouldBeProblemAsync(await octocat.GetAsync($"/v1/projects/{projectId}", Ct), HttpStatusCode.NotFound, "not_found");
        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Delete, $"/v1/projects/{projectId}?confirm=web", null, Ct), HttpStatusCode.NotFound, "not_found");
        (await octocat.GetJsonAsync($"/v1/organizations/{acmeId}/projects", Ct)).EnumerateArray()
            .Select(p => p.GetProperty("slug").GetString()).ShouldBe(["mobile"]);
        (await _host.WithDatabaseAsync(db => db.ApiKeys.CountAsync(k => k.ProjectId == projectId, Ct))).ShouldBe(0);

        var tombstone = await _host.WithDatabaseAsync(db => db.DeletedProjects.SingleAsync(Ct));
        (tombstone.ProjectId, tombstone.OrganizationId, tombstone.DeletedAt).ShouldBe((projectId, acmeId, _host.Time.GetUtcNow()));

        var entry = (await octocat.GetJsonAsync($"/v1/organizations/{acmeId}/audit", Ct)).GetProperty("items").EnumerateArray().First();
        entry.GetProperty("action").GetString().ShouldBe("project.deleted");
        entry.GetProperty("projectId").GetGuid().ShouldBe(projectId);
        entry.GetProperty("details").Deserialize<Dictionary<string, string>>().ShouldBe(
            new Dictionary<string, string> { ["name"] = "Web", ["slug"] = "web" });
        (await octocat.GetJsonAsync($"/v1/organizations/{acmeId}/audit/verify", Ct)).GetProperty("intact").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Members_CanReadButOnlyOwnersCanChangeThings()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var acme = await octocat.SendJsonAsync(HttpMethod.Post, "/v1/organizations", new { name = "Acme" }, HttpStatusCode.Created, Ct);
        acme.GetProperty("role").GetString().ShouldBe("owner");
        var acmeId = acme.GetProperty("id").GetGuid();
        var project = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{acmeId}/projects", new { name = "Web" }, HttpStatusCode.Created, Ct);
        var projectId = project.GetProperty("id").GetGuid();
        var key = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "web" }, HttpStatusCode.Created, Ct);
        var keyId = key.GetProperty("id").GetGuid();

        var added = await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{acmeId}/members", new { login = "MONA" }, HttpStatusCode.Created, Ct);
        added.GetProperty("login").GetString().ShouldBe("mona");
        added.GetProperty("role").GetString().ShouldBe("member");

        var me = await mona.GetJsonAsync("/v1/me", Ct);
        var membership = me.GetProperty("organizations").EnumerateArray().Single(o => o.GetProperty("id").GetGuid() == acmeId);
        membership.GetProperty("role").GetString().ShouldBe("member");

        (await mona.GetJsonAsync($"/v1/organizations/{acmeId}/projects", Ct)).GetArrayLength().ShouldBe(1);
        (await mona.GetJsonAsync($"/v1/projects/{projectId}", Ct)).GetProperty("slug").GetString().ShouldBe("web");
        (await mona.GetJsonAsync($"/v1/projects/{projectId}/keys", Ct)).GetArrayLength().ShouldBe(1);
        var members = await mona.GetJsonAsync($"/v1/organizations/{acmeId}/members", Ct);
        members.EnumerateArray().Select(m => m.GetProperty("login").GetString()).ShouldBe(["octocat", "mona"]); // owners first

        (HttpMethod Method, string Path, object? Body)[] ownerOnly =
        [
            (HttpMethod.Patch, $"/v1/organizations/{acmeId}", new { name = "Mine now" }),
            (HttpMethod.Post, $"/v1/organizations/{acmeId}/projects", new { name = "Sneaky" }),
            (HttpMethod.Patch, $"/v1/projects/{projectId}", new { retentionDays = 1 }),
            (HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "mine" }),
            (HttpMethod.Delete, $"/v1/projects/{projectId}/keys/{keyId}", null),
            (HttpMethod.Delete, $"/v1/projects/{projectId}?confirm=web", null),
            (HttpMethod.Post, $"/v1/organizations/{acmeId}/members", new { login = "octocat" }),
            (HttpMethod.Patch, $"/v1/organizations/{acmeId}/members/{added.GetProperty("userId").GetGuid()}", new { role = "owner" }),
        ];
        foreach (var (method, path, body) in ownerOnly)
        {
            await ShouldBeProblemAsync(await mona.SendAsync(method, path, body, Ct), HttpStatusCode.Forbidden, "forbidden");
        }

        (await _host.WithDatabaseAsync(db => db.ApiKeys.CountAsync(k => k.ProjectId == projectId && k.RevokedAt == null, Ct))).ShouldBe(1);
        (await _host.WithDatabaseAsync(db => db.Projects.CountAsync(p => p.OrganizationId == acmeId, Ct))).ShouldBe(1);
        (await _host.WithDatabaseAsync(db => db.Projects.SingleAsync(p => p.Id == projectId, Ct))).RetentionDays.ShouldBe(RetentionPolicy.DefaultDays);
    }

    [Fact]
    public async Task Outsiders_GetNotFoundForEverything()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var key = await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "k" }, HttpStatusCode.Created, Ct);
        var keyId = key.GetProperty("id").GetGuid();
        var (hubotOrganizationId, hubotProjectId) = await hubot.PersonalAsync(Ct);

        (HttpMethod Method, string Path, object? Body)[] requests =
        [
            (HttpMethod.Get, $"/v1/organizations/{organizationId}/projects", null),
            (HttpMethod.Get, $"/v1/organizations/{organizationId}/members", null),
            (HttpMethod.Get, $"/v1/projects/{projectId}", null),
            (HttpMethod.Get, $"/v1/projects/{projectId}/keys", null),
            (HttpMethod.Patch, $"/v1/organizations/{organizationId}", new { name = "Pwned" }),
            (HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", new { name = "Pwned" }),
            (HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "hubot", role = "owner" }),
            (HttpMethod.Patch, $"/v1/projects/{projectId}", new { name = "Pwned" }),
            (HttpMethod.Post, $"/v1/projects/{projectId}/keys", new { name = "pwned" }),
            (HttpMethod.Delete, $"/v1/projects/{projectId}/keys/{keyId}", null),
            (HttpMethod.Delete, $"/v1/projects/{projectId}?confirm=default", null),
            // Someone else's key through hubot's own project.
            (HttpMethod.Delete, $"/v1/projects/{hubotProjectId}/keys/{keyId}", null),
            (HttpMethod.Get, $"/v1/organizations/{Guid.CreateVersion7()}/projects", null),
        ];
        foreach (var (method, path, body) in requests)
        {
            await ShouldBeProblemAsync(await hubot.SendAsync(method, path, body, Ct), HttpStatusCode.NotFound, "not_found");
        }

        (await _host.WithDatabaseAsync(db => db.ApiKeys.SingleAsync(k => k.Id == keyId, Ct))).RevokedAt.ShouldBeNull();
        (await _host.WithDatabaseAsync(db => db.Projects.AnyAsync(p => p.Id == projectId, Ct))).ShouldBeTrue();
        (await _host.WithDatabaseAsync(db => db.Memberships.CountAsync(m => m.OrganizationId == organizationId, Ct))).ShouldBe(1);
        (await _host.WithDatabaseAsync(db => db.Organizations.SingleAsync(o => o.Id == organizationId, Ct))).Name.ShouldBe("octocat");
        (await hubot.GetJsonAsync($"/v1/organizations/{hubotOrganizationId}/projects", Ct)).GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task AnOrganisation_AlwaysKeepsAnOwner()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);
        var octocatId = await UserIdAsync("octocat");
        var monaId = await UserIdAsync("mona");

        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Patch, $"/v1/organizations/{organizationId}/members/{octocatId}", new { role = "member" }, Ct),
            HttpStatusCode.Conflict,
            "last_owner");
        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Delete, $"/v1/organizations/{organizationId}/members/{octocatId}", null, Ct),
            HttpStatusCode.Conflict,
            "last_owner");

        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona", role = "owner" }, HttpStatusCode.Created, Ct);
        var demoted = await octocat.SendJsonAsync(
            HttpMethod.Patch, $"/v1/organizations/{organizationId}/members/{octocatId}", new { role = "member" }, HttpStatusCode.OK, Ct);
        demoted.GetProperty("role").GetString().ShouldBe("member");

        await mona.SendJsonAsync(HttpMethod.Delete, $"/v1/organizations/{organizationId}/members/{octocatId}", null, HttpStatusCode.NoContent, Ct);
        await ShouldBeProblemAsync(
            await mona.SendAsync(HttpMethod.Delete, $"/v1/organizations/{organizationId}/members/{monaId}", null, Ct),
            HttpStatusCode.Conflict,
            "last_owner");
        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Get, $"/v1/organizations/{organizationId}/projects", null, Ct),
            HttpStatusCode.NotFound,
            "not_found");
    }

    [Fact]
    public async Task TwoOwnersDemotingEachOtherAtOnce_LeaveOneOwner()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona", role = "owner" }, HttpStatusCode.Created, Ct);
        var octocatId = await UserIdAsync("octocat");
        var monaId = await UserIdAsync("mona");

        var responses = await Task.WhenAll(
            octocat.SendAsync(HttpMethod.Patch, $"/v1/organizations/{organizationId}/members/{monaId}", new { role = "member" }, Ct),
            mona.SendAsync(HttpMethod.Patch, $"/v1/organizations/{organizationId}/members/{octocatId}", new { role = "member" }, Ct));

        // Whoever goes second is either no longer an owner (403) or the last one (409).
        responses.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(1);
        (await _host.WithDatabaseAsync(db => db.Memberships.CountAsync(
            m => m.OrganizationId == organizationId && m.Role == MembershipRole.Owner, Ct))).ShouldBe(1);
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task MembersCanLeave_ButNotRemoveOthers()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "hubot" }, HttpStatusCode.Created, Ct);

        await ShouldBeProblemAsync(
            await mona.SendAsync(HttpMethod.Delete, $"/v1/organizations/{organizationId}/members/{await UserIdAsync("hubot")}", null, Ct),
            HttpStatusCode.Forbidden,
            "forbidden");
        await mona.SendJsonAsync(HttpMethod.Delete, $"/v1/organizations/{organizationId}/members/{await UserIdAsync("mona")}", null, HttpStatusCode.NoContent, Ct);
        (await mona.GetJsonAsync("/v1/me", Ct)).GetProperty("organizations").GetArrayLength().ShouldBe(1); // only mona's own
        (await hubot.GetJsonAsync($"/v1/organizations/{organizationId}/projects", Ct)).GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task AddingMembers_ChecksTheLoginAndTheRole()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        await _host.SignInAsync(2, "mona", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/organizations/{organizationId}/members";

        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { login = "never-signed-in" }, Ct), HttpStatusCode.NotFound, "user_not_found");
        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { login = "mona", role = "admin" }, Ct), HttpStatusCode.BadRequest, "validation_failed");
        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { login = "mo na" }, Ct), HttpStatusCode.BadRequest, "validation_failed");
        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { login = "m%" }, Ct), HttpStatusCode.BadRequest, "validation_failed");
        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { login = "octocat" }, Ct), HttpStatusCode.Conflict, "already_member");
        await octocat.SendJsonAsync(HttpMethod.Post, path, new { login = "mona" }, HttpStatusCode.Created, Ct);
        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { login = "mona" }, Ct), HttpStatusCode.Conflict, "already_member");
        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Patch, $"{path}/{Guid.CreateVersion7()}", new { role = "owner" }, Ct),
            HttpStatusCode.NotFound,
            "not_found");
    }

    [Fact]
    public async Task ALoginThatChangedHands_IsNotGuessed()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        await _host.SignInAsync(2, "mona", Ct);
        await _host.SignInAsync(4, "Mona", Ct); // a different account now holds the login; user 2 has not signed in since
        var (organizationId, _) = await octocat.PersonalAsync(Ct);

        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, Ct),
            HttpStatusCode.NotFound,
            "user_not_found");
    }

    [Theory]
    [InlineData("""{"name":""}""", "name")]
    [InlineData("""{"name":"   "}""", "name")]
    [InlineData("""{"name":"a\u0000b"}""", "name")]
    [InlineData("""{"name":"evil‮exe.txt"}""", "name")]
    [InlineData("""{"name":"Web","slug":"Not A Slug"}""", "slug")]
    [InlineData("""{"name":"Web","slug":"-web"}""", "slug")]
    [InlineData("""{"name":"Web","retentionDays":14}""", "retentionDays")]
    [InlineData("""{"name":"Web","retentionDays":0}""", "retentionDays")]
    [InlineData("{}", "name")]
    public async Task InvalidProjects_AreRefusedWithTheField(string json, string field)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);

        using var response = await octocat.SendAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", JsonDocument.Parse(json).RootElement, Ct);

        var problem = await ShouldBeProblemAsync(response, HttpStatusCode.BadRequest, "validation_failed");
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task ANameOfExactly100Characters_IsAccepted_101IsNot()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/organizations/{organizationId}/projects";

        await octocat.SendJsonAsync(HttpMethod.Post, path, new { name = new string('a', 100) }, HttpStatusCode.Created, Ct);
        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { name = new string('b', 101) }, Ct), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task ASlugIsUniqueWithinAnOrganisation()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);
        var (hubotOrganizationId, _) = await hubot.PersonalAsync(Ct);

        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", new { name = "Default" }, Ct),
            HttpStatusCode.Conflict,
            "slug_taken");
        await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", new { name = "Default", slug = "default-2" }, HttpStatusCode.Created, Ct);
        await hubot.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{hubotOrganizationId}/projects", new { name = "Other", slug = "default-2" }, HttpStatusCode.Created, Ct);
    }

    [Fact]
    public async Task UpdatingAProject_ChangesNameAndRetentionButNeverTheSlug()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);

        var updated = await octocat.SendJsonAsync(
            HttpMethod.Patch, $"/v1/projects/{projectId}", new { name = "Production", retentionDays = 7, slug = "ignored" }, HttpStatusCode.OK, Ct);

        updated.GetProperty("name").GetString().ShouldBe("Production");
        updated.GetProperty("retentionDays").GetInt32().ShouldBe(7);
        updated.GetProperty("slug").GetString().ShouldBe("default");
        var stored = await _host.WithDatabaseAsync(db => db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, Ct));
        (stored.Name, stored.RetentionDays, stored.Slug).ShouldBe(("Production", (short)7, "default"));

        await ShouldBeProblemAsync(
            await octocat.SendAsync(HttpMethod.Patch, $"/v1/projects/{projectId}", new { retentionDays = 365 }, Ct),
            HttpStatusCode.BadRequest,
            "validation_failed");
    }

    [Fact]
    public async Task Organisations_CanBeCreatedAndRenamed()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var created = await octocat.SendJsonAsync(HttpMethod.Post, "/v1/organizations", new { name = "  Acme Corp  " }, HttpStatusCode.Created, Ct);
        created.GetProperty("name").GetString().ShouldBe("Acme Corp");
        var id = created.GetProperty("id").GetGuid();

        var renamed = await octocat.SendJsonAsync(HttpMethod.Patch, $"/v1/organizations/{id}", new { name = "Acme" }, HttpStatusCode.OK, Ct);

        renamed.GetProperty("name").GetString().ShouldBe("Acme");
        renamed.GetProperty("role").GetString().ShouldBe("owner");
        var names = (await octocat.GetJsonAsync("/v1/me", Ct)).GetProperty("organizations").EnumerateArray().Select(o => o.GetProperty("name").GetString());
        names.ShouldBe(["Acme", "octocat"]);
        (await octocat.GetJsonAsync($"/v1/organizations/{id}/projects", Ct)).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task ActiveKeys_AreLimitedPerProject()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        await _host.WithDatabaseAsync(async db =>
        {
            for (var i = 0; i < ProjectEndpoints.MaxActiveKeysPerProject - 1; i++)
            {
                db.ApiKeys.Add(new ApiKey
                {
                    Id = Guid.CreateVersion7(),
                    ProjectId = projectId,
                    Prefix = $"test{i:D4}",
                    SecretHash = "not-a-real-hash",
                    Name = $"key {i}",
                    CreatedAt = _host.Time.GetUtcNow(),
                });
            }

            return await db.SaveChangesAsync(Ct);
        });
        var path = $"/v1/projects/{projectId}/keys";

        var last = await octocat.SendJsonAsync(HttpMethod.Post, path, new { name = "last" }, HttpStatusCode.Created, Ct);
        await ShouldBeProblemAsync(await octocat.SendAsync(HttpMethod.Post, path, new { name = "one too many" }, Ct), HttpStatusCode.Conflict, "limit_reached");

        await octocat.SendJsonAsync(HttpMethod.Delete, $"{path}/{last.GetProperty("id").GetGuid()}", null, HttpStatusCode.NoContent, Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, path, new { name = "replacement" }, HttpStatusCode.Created, Ct);
        (await octocat.GetJsonAsync(path, Ct)).GetArrayLength().ShouldBe(ProjectEndpoints.MaxActiveKeysPerProject + 1);
    }

    [Fact]
    public async Task Changes_NeedTheCsrfTokenAndASameOriginRequest()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var path = $"/v1/projects/{projectId}/keys";

        using var noToken = await octocat.Browser.SendAsync(
            HttpMethod.Post,
            path,
            request =>
            {
                request.Headers.Add("Sec-Fetch-Site", "same-origin");
                request.Content = System.Net.Http.Json.JsonContent.Create(new { name = "csrf" });
            },
            Ct);
        await ShouldBeProblemAsync(noToken, HttpStatusCode.Forbidden, "csrf_rejected");

        using var crossSite = await octocat.Browser.SendAsync(
            HttpMethod.Post,
            path,
            request =>
            {
                request.Headers.Add("Sec-Fetch-Site", "cross-site");
                request.Content = System.Net.Http.Json.JsonContent.Create(new { name = "csrf" });
            },
            Ct);
        await ShouldBeProblemAsync(crossSite, HttpStatusCode.Forbidden, "csrf_rejected");

        (await _host.WithDatabaseAsync(db => db.ApiKeys.CountAsync(k => k.ProjectId == projectId, Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task WithoutASession_EverythingIsUnauthorised()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var anonymous = _host.Browser();

        foreach (var path in new[] { $"/v1/organizations/{organizationId}/projects", $"/v1/projects/{projectId}", $"/v1/projects/{projectId}/keys" })
        {
            await ShouldBeProblemAsync(await anonymous.GetAsync(path, Ct), HttpStatusCode.Unauthorized, "not_signed_in");
        }
    }

    [Fact]
    public async Task OversizedBodies_AreRefused()
    {
        // The limit is applied by the server (Kestrel), which the in-memory test server is not.
        await using var database = await TestDatabase.CreateAsync(infrastructure);
        await using var kestrel = await DashboardHost.StartAsync(infrastructure, database, Ct, kestrel: true);
        var octocat = await kestrel.SignInAsync(1, "octocat", Ct);
        var (organizationId, _) = await octocat.PersonalAsync(Ct);

        using var response = await octocat.SendAsync(
            HttpMethod.Post,
            $"/v1/organizations/{organizationId}/projects",
            new { name = "Web", padding = new string('x', 20_000) },
            Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await kestrel.WithDatabaseAsync(db => db.Projects.CountAsync(p => p.OrganizationId == organizationId, Ct))).ShouldBe(1);
        await octocat.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", new { name = "Web", padding = new string('x', 10_000) }, HttpStatusCode.Created, Ct);
    }

    private async Task<ApiKeyAuthentication> AuthenticateAsync(string key)
    {
        ApiKeyAuthentication result = null!;
        await _host.WithServicesAsync(async services =>
            result = await services.GetRequiredService<ApiKeyAuthenticator>().AuthenticateAsync(key, Ct));
        return result;
    }

    private Task<Guid> UserIdAsync(string login) =>
        _host.WithDatabaseAsync(db => db.Users.Where(u => u.Login == login).Select(u => u.Id).SingleAsync(Ct));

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
