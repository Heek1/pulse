using Pulse.Data.ApiKeys;

namespace Pulse.UnitTests.Data;

public sealed class KeyRevocationTests
{
    // Repetitive ids, so the messages below cannot be mistaken for secrets by a scanner.
    private static readonly Guid KeyId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Messages_RoundTrip()
    {
        KeyRevocation.Key(KeyId).ToString().ShouldBe("key:" + new string('1', 32));
        KeyRevocation.Project(ProjectId).ToString().ShouldBe("project:" + new string('2', 32));

        foreach (var revocation in new[] { KeyRevocation.Key(KeyId), KeyRevocation.Project(ProjectId) })
        {
            KeyRevocation.TryParse(revocation.ToString(), out var parsed).ShouldBeTrue();
            parsed.ShouldBe(revocation);
        }
    }

    public static TheoryData<string> NotRevocations() => new()
    {
        "",
        "key:",
        "key:not-a-guid",
        "key:" + KeyId.ToString("D"), // only the compact form is sent
        "KEY:" + KeyId.ToString("N"),
        "org:" + KeyId.ToString("N"),
        "project:" + ProjectId.ToString("N")[1..],
    };

    [Theory]
    [InlineData(null)]
    [MemberData(nameof(NotRevocations))]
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
