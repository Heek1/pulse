using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Data;
using Pulse.Data.Sessions;
using Pulse.Data.Tenancy;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>Server-side dashboard sessions and first sign-in provisioning (decision 0015).</summary>
public sealed class SessionStoreTests(InfrastructureFixture infrastructure)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OnlyAHashOfTheTokenIsStored()
    {
        await using var host = await DataTestHost.CreateAsync(infrastructure, Ct);
        var userId = await SignInAsync(host, Profile(1, "octocat"));

        var session = await UseAsync(host, store => store.CreateAsync(userId, previousToken: null, Ct));

        session.Token.Length.ShouldBe(43);
        session.CookieExpiresAt.ShouldBe(DataTestHost.DefaultNow + SessionStore.Lifetime);
        await using var scope = host.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<PulseDbContext>().Sessions.SingleAsync(Ct);
        stored.TokenHash.ShouldBe(SHA256.HashData(Encoding.UTF8.GetBytes(session.Token)));
        stored.ExpiresAt.ShouldBe(DataTestHost.DefaultNow + SessionStore.IdleTimeout);
        (await UseAsync(host, store => store.FindAsync(session.Token, Ct)))
            .ShouldBe(new SessionUser(userId, "octocat", "Octo Cat", "https://avatars.githubusercontent.com/u/1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // the right shape, never issued
    public async Task UnknownTokens_FindNobody(string token)
    {
        await using var host = await DataTestHost.CreateAsync(infrastructure, Ct);
        var userId = await SignInAsync(host, Profile(1, "octocat"));
        _ = await UseAsync(host, store => store.CreateAsync(userId, previousToken: null, Ct));

        (await UseAsync(host, store => store.FindAsync(token, Ct))).ShouldBeNull();
        (await UseAsync(host, store => store.FindAsync(new string('A', 100_000), Ct))).ShouldBeNull();
    }

    [Fact]
    public async Task UsingASession_MovesItsExpiryAtMostOnceAnHour()
    {
        await using var host = await DataTestHost.CreateAsync(infrastructure, Ct);
        var userId = await SignInAsync(host, Profile(1, "octocat"));
        var session = await UseAsync(host, store => store.CreateAsync(userId, previousToken: null, Ct));

        host.Time.Advance(TimeSpan.FromMinutes(30));
        _ = await UseAsync(host, store => store.FindAsync(session.Token, Ct));
        (await ExpiryAsync(host)).ShouldBe(DataTestHost.DefaultNow + SessionStore.IdleTimeout);

        host.Time.Advance(TimeSpan.FromMinutes(31));
        _ = await UseAsync(host, store => store.FindAsync(session.Token, Ct));
        (await ExpiryAsync(host)).ShouldBe(host.Time.GetUtcNow() + SessionStore.IdleTimeout);
    }

    [Fact]
    public async Task Maintenance_RemovesOnlyExpiredSessions()
    {
        await using var host = await DataTestHost.CreateAsync(infrastructure, Ct);
        var userId = await SignInAsync(host, Profile(1, "octocat"));
        _ = await UseAsync(host, store => store.CreateAsync(userId, previousToken: null, Ct));
        host.Time.Advance(TimeSpan.FromDays(2));
        var recent = await UseAsync(host, store => store.CreateAsync(userId, previousToken: null, Ct));

        host.Time.Advance(TimeSpan.FromDays(5)); // the first session has gone unused for 7 days

        (await UseAsync(host, store => store.DeleteExpiredAsync(Ct))).ShouldBe(1);
        (await UseAsync(host, store => store.FindAsync(recent.Token, Ct))).ShouldNotBeNull();
    }

    [Fact]
    public async Task SigningOutEverywhere_EndsEverySessionOfThatUserOnly()
    {
        await using var host = await DataTestHost.CreateAsync(infrastructure, Ct);
        var octocat = await SignInAsync(host, Profile(1, "octocat"));
        var hubot = await SignInAsync(host, Profile(2, "hubot"));
        _ = await UseAsync(host, store => store.CreateAsync(octocat, previousToken: null, Ct));
        _ = await UseAsync(host, store => store.CreateAsync(octocat, previousToken: null, Ct));
        var other = await UseAsync(host, store => store.CreateAsync(hubot, previousToken: null, Ct));

        (await UseAsync(host, store => store.DeleteAllAsync(octocat, Ct))).ShouldBe(2);
        (await UseAsync(host, store => store.FindAsync(other.Token, Ct)))!.Login.ShouldBe("hubot");
    }

    [Fact]
    public async Task TheSameAccountSigningInTwiceAtOnce_GetsOneUserAndOneOrganisation()
    {
        await using var host = await DataTestHost.CreateAsync(infrastructure, Ct);

        var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SignInAsync(host, Profile(1, "octocat"))));

        ids.Distinct().ShouldHaveSingleItem();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        (await db.Users.CountAsync(Ct)).ShouldBe(1);
        (await db.Organizations.CountAsync(Ct)).ShouldBe(1);
        (await db.Projects.CountAsync(Ct)).ShouldBe(1);
        (await db.Memberships.CountAsync(Ct)).ShouldBe(1);
    }

    private static GitHubProfile Profile(long id, string login) =>
        new(id, login, "Octo Cat", Email: null, $"https://avatars.githubusercontent.com/u/{id}");

    private static async Task<Guid> SignInAsync(DataTestHost host, GitHubProfile profile)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UserProvisioner>().SignInAsync(profile, Ct);
    }

    private static async Task<T> UseAsync<T>(DataTestHost host, Func<SessionStore, Task<T>> action)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<SessionStore>());
    }

    private static async Task<DateTimeOffset> ExpiryAsync(DataTestHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PulseDbContext>().Sessions.Select(s => s.ExpiresAt).SingleAsync(Ct);
    }
}
