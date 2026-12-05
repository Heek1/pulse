using Microsoft.Extensions.DependencyInjection;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Tenancy;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

public sealed class ProjectProvisionerTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private DataTestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _host = await DataTestHost.CreateAsync(infrastructure, Ct);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task EnsureProject_IsIdempotent()
    {
        var first = await EnsureAsync("demo");
        var second = await EnsureAsync("demo");
        var other = await EnsureAsync("shop-bot");

        second.ShouldBe(first);
        other.ShouldNotBe(first);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Demo")]
    [InlineData("-demo")]
    [InlineData("demo-")]
    [InlineData("de mo")]
    [InlineData("demo/../x")]
    public async Task EnsureProject_RejectsInvalidSlugs(string slug) =>
        await Should.ThrowAsync<ArgumentException>(() => EnsureAsync(slug));

    private async Task<Guid> EnsureAsync(string slug)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        return await new ProjectProvisioner(db, _host.Time, new AuditLog(db, _host.Time)).EnsureProjectAsync(slug, Ct);
    }
}
