using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.ApiKeys;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

public sealed class ApiKeyTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private DataTestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApiKeyAuthenticator Authenticator => _host.Services.GetRequiredService<ApiKeyAuthenticator>();

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    public async ValueTask InitializeAsync() => _host = await DataTestHost.CreateAsync(infrastructure, Ct);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task IssuedKey_AuthenticatesAsItsProject_WithTheProjectsRetention()
    {
        var project = await _host.CreateProjectAsync(retentionDays: 7, Ct);
        var issued = await IssueAsync(project);

        var result = await Authenticator.AuthenticateAsync(issued.Key, Ct);

        result.Status.ShouldBe(ApiKeyAuthenticationStatus.Success);
        result.Principal.ShouldBe(new ApiKeyPrincipal(issued.Id, project, 7));
    }

    [Fact]
    public async Task IssuedKey_IsStoredOnlyAsPrefixAndArgon2idHash()
    {
        var issued = await IssueAsync(await _host.CreateProjectAsync(cancellationToken: Ct));
        ApiKeyFormat.TryParse(issued.Key, out var parts).ShouldBeTrue();

        await using var command = DataSource.CreateCommand("SELECT prefix, secret_hash FROM api_keys");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();

        reader.GetString(0).ShouldBe(issued.Prefix);
        reader.GetString(1).ShouldStartWith("$argon2id$v=19$m=19456,t=2,p=1$");
        reader.GetString(1).ShouldNotContain(parts.Secret);
        issued.ToString().ShouldNotContain(parts.Secret);
    }

    [Fact]
    public async Task Authenticate_RejectsMalformedUnknownAndWrongSecretKeys()
    {
        var issued = await IssueAsync(await _host.CreateProjectAsync(cancellationToken: Ct));
        var wrongSecret = new ApiKeyParts(issued.Prefix, ApiKeyFormat.Generate().Secret).ToKey();

        (await Authenticator.AuthenticateAsync("Bearer nonsense", Ct)).Status.ShouldBe(ApiKeyAuthenticationStatus.Malformed);
        (await Authenticator.AuthenticateAsync(null, Ct)).Status.ShouldBe(ApiKeyAuthenticationStatus.Malformed);
        (await Authenticator.AuthenticateAsync(ApiKeyFormat.Generate().ToKey(), Ct)).Status.ShouldBe(ApiKeyAuthenticationStatus.Unknown);
        (await Authenticator.AuthenticateAsync(wrongSecret, Ct)).Status.ShouldBe(ApiKeyAuthenticationStatus.Invalid);
    }

    [Fact]
    public async Task Revocation_TakesEffectOnceTheCachedVerificationExpires()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var issued = await IssueAsync(project);
        (await Authenticator.AuthenticateAsync(issued.Key, Ct)).Succeeded.ShouldBeTrue();

        (await RevokeAsync(project, issued.Id)).ShouldBeTrue();

        // Cached for up to a minute: documented behaviour that keeps ingest off PostgreSQL.
        (await Authenticator.AuthenticateAsync(issued.Key, Ct)).Succeeded.ShouldBeTrue();

        _host.Time.Advance(ApiKeyAuthenticator.CacheDuration + TimeSpan.FromSeconds(1));
        (await Authenticator.AuthenticateAsync(issued.Key, Ct)).Status.ShouldBe(ApiKeyAuthenticationStatus.Revoked);
    }

    [Fact]
    public async Task Forgetting_StopsCachedKeysAtOnce_ButOnlyThoseItCovers()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var other = await _host.CreateProjectAsync(cancellationToken: Ct);
        var first = await IssueAsync(project);
        var second = await IssueAsync(project);
        var elsewhere = await IssueAsync(other);
        foreach (var issued in new[] { first, second, elsewhere })
        {
            (await Authenticator.AuthenticateAsync(issued.Key, Ct)).Succeeded.ShouldBeTrue();
        }

        // Revoked behind the cache's back: still served from it until forgotten.
        (await RevokeAsync(other, elsewhere.Id)).ShouldBeTrue();
        (await RevokeAsync(project, first.Id)).ShouldBeTrue();
        Authenticator.Forget(KeyRevocation.Key(first.Id));
        (await Authenticator.AuthenticateAsync(first.Key, Ct)).Status.ShouldBe(ApiKeyAuthenticationStatus.Revoked);
        (await Authenticator.AuthenticateAsync(second.Key, Ct)).Succeeded.ShouldBeTrue();

        await using (var delete = DataSource.CreateCommand("DELETE FROM projects WHERE id = @p"))
        {
            delete.Parameters.AddWithValue("p", project);
            await delete.ExecuteNonQueryAsync(Ct);
        }

        Authenticator.Forget(KeyRevocation.Project(project));
        (await Authenticator.AuthenticateAsync(second.Key, Ct)).Status.ShouldBe(ApiKeyAuthenticationStatus.Unknown);
        (await Authenticator.AuthenticateAsync(elsewhere.Key, Ct)).Succeeded.ShouldBeTrue(); // another project's key: still cached
    }

    [Fact]
    public async Task Revocation_IsScopedToTheKeysOwnProject()
    {
        var owner = await _host.CreateProjectAsync(cancellationToken: Ct);
        var other = await _host.CreateProjectAsync(cancellationToken: Ct);
        var issued = await IssueAsync(owner);

        (await RevokeAsync(other, issued.Id)).ShouldBeFalse();

        _host.Time.Advance(ApiKeyAuthenticator.CacheDuration + TimeSpan.FromSeconds(1));
        (await Authenticator.AuthenticateAsync(issued.Key, Ct)).Succeeded.ShouldBeTrue();
        (await RevokeAsync(owner, issued.Id)).ShouldBeTrue();
        (await RevokeAsync(owner, issued.Id)).ShouldBeFalse(); // already revoked
    }

    [Fact]
    public async Task Authenticate_RecordsWhenTheKeyWasLastUsed()
    {
        var issued = await IssueAsync(await _host.CreateProjectAsync(cancellationToken: Ct));

        await Authenticator.AuthenticateAsync(issued.Key, Ct);

        await using var command = DataSource.CreateCommand("SELECT last_used_at FROM api_keys");
        ((DateTime)(await command.ExecuteScalarAsync(Ct))!).ShouldBe(DataTestHost.DefaultNow.UtcDateTime);
    }

    [Fact]
    public async Task Authenticate_ConcurrentRequestsForOneKeyAllSucceed()
    {
        var issued = await IssueAsync(await _host.CreateProjectAsync(cancellationToken: Ct));

        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => Authenticator.AuthenticateAsync(issued.Key, Ct)));

        results.ShouldAllBe(r => r.Succeeded);
    }

    private async Task<IssuedApiKey> IssueAsync(Guid project)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().IssueAsync(project, "production", AuditActor.CommandLine, Ct);
    }

    private async Task<bool> RevokeAsync(Guid project, Guid key)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().RevokeAsync(project, key, AuditActor.CommandLine, Ct);
    }
}
