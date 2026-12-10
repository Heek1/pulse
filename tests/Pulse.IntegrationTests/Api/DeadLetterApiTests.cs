using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Data.Entities;
using Pulse.Data.Ingest;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Dead letters (decision 0041): members list their project's, never their content;
/// owners send them back to the ingest stream, which stops when it is full, or delete
/// them; every change is audited; outsiders see nothing.
/// </summary>
public sealed class DeadLetterApiTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const int MaxBacklog = 20;
    private const string Secret = "the customer's private prompt";

    private TestDatabase _database = null!;
    private DashboardHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    private IDatabase Redis => _host.App.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    private RedisKeys Keys => _host.App.Services.GetRequiredService<RedisKeys>();

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        _host = await DashboardHost.StartAsync(
            infrastructure, _database, Ct, settings: new Dictionary<string, string?> { ["Pulse:Ingest:MaxBacklog"] = MaxBacklog.ToString() });
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task Members_SeeTheirProjectsDeadLetters_NewestFirst_WithoutTheirContent_AndOutsidersNothing()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        await DeadLetterAsync(projectId, "1-0", "chat");
        _host.Time.Advance(TimeSpan.FromSeconds(1));
        var newest = await DeadLetterAsync(projectId, "2-0", "search");
        var path = $"/v1/projects/{projectId}/dead-letters";

        var listed = await mona.GetJsonAsync(path, Ct);

        listed.GetRawText().ShouldNotContain(Secret);
        (listed.GetProperty("total").GetInt32(), listed.GetProperty("notKept").GetInt64(), listed.GetProperty("limit").GetInt32()).ShouldBe((2, 0L, 1000));
        listed.GetProperty("next").ValueKind.ShouldBe(JsonValueKind.Null);
        var first = listed.GetProperty("items")[0];
        first.GetProperty("id").GetGuid().ShouldBe(newest);
        first.GetProperty("error").GetString().ShouldBe("InvalidOperationException: bad data");
        (first.GetProperty("failures").GetInt32(), first.GetProperty("spans").GetInt32(), first.GetProperty("traces").GetInt32()).ShouldBe((3, 1, 1));
        first.GetProperty("spanNames").EnumerateArray().Select(n => n.GetString()).ShouldBe(["search"]);
        first.GetProperty("receivedAt").GetDateTimeOffset().ShouldBe(Now);
        first.GetProperty("failedAt").GetDateTimeOffset().ShouldBe(Now);
        first.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(Now.AddDays(7));
        listed.GetProperty("items")[1].GetProperty("spanNames")[0].GetString().ShouldBe("chat");

        using var outside = await hubot.GetAsync(path, Ct);
        outside.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ThePages_FollowTheIdOfTheLastDeadLetter()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        for (var i = 0; i < DeadLetters.PageSize + 2; i++)
        {
            await DeadLetterAsync(projectId, $"{i}-0");
            _host.Time.Advance(TimeSpan.FromMilliseconds(5));
        }

        var path = $"/v1/projects/{projectId}/dead-letters";
        var page = await octocat.GetJsonAsync(path, Ct);
        page.GetProperty("items").GetArrayLength().ShouldBe(DeadLetters.PageSize);
        var next = page.GetProperty("next").GetString().ShouldNotBeNull();
        next.ShouldBe(page.GetProperty("items")[DeadLetters.PageSize - 1].GetProperty("id").GetString());

        var rest = await octocat.GetJsonAsync($"{path}?before={next}", Ct);
        rest.GetProperty("items").GetArrayLength().ShouldBe(2);
        rest.GetProperty("next").ValueKind.ShouldBe(JsonValueKind.Null);
        rest.GetProperty("total").GetInt32().ShouldBe(DeadLetters.PageSize + 2);

        (await octocat.SendJsonAsync(HttpMethod.Get, $"{path}?before=not-an-id", null, HttpStatusCode.BadRequest, Ct))
            .GetProperty("code").GetString().ShouldBe("validation_failed");
    }

    [Fact]
    public async Task AnOwnersRetry_PutsTheEntryBackOnTheStream_ForgetsIt_AndIsAudited()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var hubot = await _host.SignInAsync(3, "hubot", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        var id = await DeadLetterAsync(projectId, "1-0");
        var body = await _host.WithDatabaseAsync(db => db.DeadLetters.Where(d => d.Id == id).Select(d => d.Body).SingleAsync(Ct));
        var path = $"/v1/projects/{projectId}/dead-letters/{id}/retry";

        (await mona.SendJsonAsync(HttpMethod.Post, path, null, HttpStatusCode.Forbidden, Ct)).GetProperty("code").GetString().ShouldBe("forbidden");
        await hubot.SendJsonAsync(HttpMethod.Post, path, null, HttpStatusCode.NotFound, Ct);
        (await Redis.StreamLengthAsync(Keys.SpanStream)).ShouldBe(0);

        var retried = await octocat.SendJsonAsync(HttpMethod.Post, path, null, HttpStatusCode.Accepted, Ct);

        (retried.GetProperty("retried").GetInt32(), retried.GetProperty("remaining").GetInt32()).ShouldBe((1, 0));
        var entry = (await Redis.StreamRangeAsync(Keys.SpanStream)).ShouldHaveSingleItem();
        ((string?)entry["project"]).ShouldBe(projectId.ToString("N"));
        ((byte[]?)entry["body"]).ShouldBe(body);
        (await _host.WithDatabaseAsync(db => db.DeadLetters.CountAsync(Ct))).ShouldBe(0);
        var audit = await LastAuditAsync(organizationId);
        (audit.Action, audit.ProjectId).ShouldBe(("dead_letters.retried", projectId));
        Details(audit).ShouldBe(new Dictionary<string, string> { ["count"] = "1", ["spans"] = "1" });

        await octocat.SendJsonAsync(HttpMethod.Post, path, null, HttpStatusCode.NotFound, Ct);
    }

    [Fact]
    public async Task RetryingAll_SendsTheOldestFirst_AndStopsWhenTheStreamIsFull()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await DeadLetterAsync(projectId, "1-0");
        _host.Time.Advance(TimeSpan.FromSeconds(1));
        await DeadLetterAsync(projectId, "2-0");
        _host.Time.Advance(TimeSpan.FromSeconds(1));
        var newest = await DeadLetterAsync(projectId, "3-0");
        for (var i = 0; i < MaxBacklog - 2; i++)
        {
            await Redis.StreamAddAsync(Keys.SpanStream, [new("v", "1"), new("body", "{}")]); // traffic the workers have not read yet
        }

        var path = $"/v1/projects/{projectId}/dead-letters/retry";
        var retried = await octocat.SendJsonAsync(HttpMethod.Post, path, null, HttpStatusCode.Accepted, Ct);

        (retried.GetProperty("retried").GetInt32(), retried.GetProperty("remaining").GetInt32()).ShouldBe((2, 1));
        (await _host.WithDatabaseAsync(db => db.DeadLetters.Select(d => d.Id).SingleAsync(Ct))).ShouldBe(newest);
        Details(await LastAuditAsync(organizationId)).ShouldBe(new Dictionary<string, string> { ["count"] = "2", ["spans"] = "2" });

        using var busy = await octocat.SendAsync(HttpMethod.Post, path, null, Ct);
        busy.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        busy.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(5));
        (await busy.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("ingest_busy");
        (await _host.WithDatabaseAsync(db => db.DeadLetters.CountAsync(Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task DeletingOneOrAll_IsForOwners_AndAudited_WithTheCountOfThoseNotKept()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        await octocat.SendJsonAsync(HttpMethod.Post, $"/v1/organizations/{organizationId}/members", new { login = "mona" }, HttpStatusCode.Created, Ct);
        var first = await DeadLetterAsync(projectId, "1-0");
        await DeadLetterAsync(projectId, "2-0");
        await _host.WithDatabaseAsync(async db =>
        {
            db.DeadLetterOverflows.Add(new DeadLetterOverflow { ProjectId = projectId, Count = 5, FirstAt = Now, LastAt = Now });
            return await db.SaveChangesAsync(Ct);
        });
        var path = $"/v1/projects/{projectId}/dead-letters";

        await mona.SendJsonAsync(HttpMethod.Delete, $"{path}/{first}", null, HttpStatusCode.Forbidden, Ct);
        await mona.SendJsonAsync(HttpMethod.Delete, path, null, HttpStatusCode.Forbidden, Ct);

        await octocat.SendJsonAsync(HttpMethod.Delete, $"{path}/{first}", null, HttpStatusCode.NoContent, Ct);
        Details(await LastAuditAsync(organizationId)).ShouldBe(new Dictionary<string, string> { ["count"] = "1" });
        var listed = await mona.GetJsonAsync(path, Ct);
        (listed.GetProperty("total").GetInt32(), listed.GetProperty("notKept").GetInt64()).ShouldBe((1, 5L));
        listed.GetProperty("lastNotKeptAt").GetDateTimeOffset().ShouldBe(Now);

        await octocat.SendJsonAsync(HttpMethod.Delete, path, null, HttpStatusCode.NoContent, Ct);
        var audit = await LastAuditAsync(organizationId);
        audit.Action.ShouldBe("dead_letters.deleted");
        Details(audit).ShouldBe(new Dictionary<string, string> { ["count"] = "1", ["notKept"] = "5" });
        (await _host.WithDatabaseAsync(db => db.DeadLetters.CountAsync(Ct))).ShouldBe(0);
        (await _host.WithDatabaseAsync(db => db.DeadLetterOverflows.CountAsync(Ct))).ShouldBe(0);

        var entries = await _host.WithDatabaseAsync(db => db.AuditEntries.CountAsync(Ct));
        await octocat.SendJsonAsync(HttpMethod.Delete, path, null, HttpStatusCode.NoContent, Ct);
        (await _host.WithDatabaseAsync(db => db.AuditEntries.CountAsync(Ct))).ShouldBe(entries); // nothing deleted, nothing recorded
    }

    /// <summary>A dead letter as the worker keeps it: one span, with content that must never reach a browser.</summary>
    private async Task<Guid> DeadLetterAsync(Guid projectId, string entryId, string name = "chat")
    {
        var span = new IngestSpan(
            Guid.CreateVersion7(), 1, null, SpanKind.Llm, name, Now.AddSeconds(-2), Now.AddSeconds(-1), SpanStatus.Ok, null,
            "openai", "gpt-4.1", 10, 5, JsonSerializer.SerializeToElement(Secret), null, null, null);
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), Now, [span]), IngestJson.Envelope);
        await _host.WithServicesAsync(async services =>
            (await services.GetRequiredService<DeadLetterStore>().AddAsync(
                new DeadLetterEntry(entryId, projectId, "InvalidOperationException: bad data", 3, body), Ct)).ShouldBe(DeadLetterOutcome.Stored));
        return await _host.WithDatabaseAsync(db => db.DeadLetters.Where(d => d.EntryId == entryId).Select(d => d.Id).SingleAsync(Ct));
    }

    private Task<AuditRecord> LastAuditAsync(Guid organizationId) => _host.WithDatabaseAsync(db =>
        db.AuditEntries.AsNoTracking().Where(e => e.OrganizationId == organizationId).OrderByDescending(e => e.Seq).FirstAsync(Ct));

    private static Dictionary<string, string> Details(AuditRecord record) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(record.Details).ShouldNotBeNull();
}
