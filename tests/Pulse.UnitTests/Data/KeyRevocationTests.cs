using Pulse.Data.ApiKeys;

namespace Pulse.UnitTests.Data;

public sealed class KeyRevocationTests
{
    private static readonly Guid KeyId = Guid.Parse("0193a5f0-7b2c-7d4e-8f10-2a3b4c5d6e7f");
    private static readonly Guid ProjectId = Guid.Parse("0193a5f0-7b2c-7d4e-8f10-000000000001");

    [Fact]
    public void Messages_RoundTrip()
    {
        KeyRevocation.Key(KeyId).ToString().ShouldBe("key:0193a5f07b2c7d4e8f102a3b4c5d6e7f");
        KeyRevocation.Project(ProjectId).ToString().ShouldBe("project:0193a5f07b2c7d4e8f10000000000001");

        foreach (var revocation in new[] { KeyRevocation.Key(KeyId), KeyRevocation.Project(ProjectId) })
        {
            KeyRevocation.TryParse(revocation.ToString(), out var parsed).ShouldBeTrue();
            parsed.ShouldBe(revocation);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("key:")]
    [InlineData("key:not-a-guid")]
    [InlineData("key:0193a5f0-7b2c-7d4e-8f10-2a3b4c5d6e7f")] // only the compact form is sent
    [InlineData("KEY:0193a5f07b2c7d4e8f102a3b4c5d6e7f")]
    [InlineData("org:0193a5f07b2c7d4e8f102a3b4c5d6e7f")]
    [InlineData("project:0193a5f07b2c7d4e8f102a3b4c5d6e7")]
    public void AnythingElse_IsNotARevocation(string? message) =>
        KeyRevocation.TryParse(message, out _).ShouldBeFalse();

    [Fact]
    public void AKeyRevocation_CoversThatKeyOnly()
    {
        var revocation = KeyRevocation.Key(KeyId);

        revocation.Covers(new ApiKeyPrincipal(KeyId, ProjectId, 30)).ShouldBeTrue();
        revocation.Covers(new ApiKeyPrincipal(Guid.CreateVersion7(), ProjectId, 30)).ShouldBeFalse();
    }

    [Fact]
    public void AProjectRevocation_CoversEveryKeyOfThatProjectOnly()
    {
        var revocation = KeyRevocation.Project(ProjectId);

        revocation.Covers(new ApiKeyPrincipal(KeyId, ProjectId, 30)).ShouldBeTrue();
        revocation.Covers(new ApiKeyPrincipal(Guid.CreateVersion7(), ProjectId, 7)).ShouldBeTrue();
        revocation.Covers(new ApiKeyPrincipal(KeyId, Guid.CreateVersion7(), 30)).ShouldBeFalse();
    }
}
