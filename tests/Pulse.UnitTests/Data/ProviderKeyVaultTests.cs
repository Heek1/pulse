using Microsoft.AspNetCore.DataProtection;
using Pulse.Data.Replay;

namespace Pulse.UnitTests.Data;

public sealed class ProviderKeyVaultTests
{
    private static readonly string Key = "test-" + new string('k', 40);

    private readonly ProviderKeyVault _vault = new(new EphemeralDataProtectionProvider());

    [Fact]
    public void Protect_HidesTheKey_AndTheSameProjectAndProviderReadItBack()
    {
        var project = Guid.NewGuid();

        var stored = _vault.Protect(project, "openai", Key);

        stored.ShouldNotContain(Key);
        _vault.TryUnprotect(project, "openai", stored, out var key).ShouldBeTrue();
        key.ShouldBe(Key);
    }

    [Fact]
    public void ACiphertext_MovedToAnotherProjectOrProvider_DoesNotDecrypt()
    {
        var project = Guid.NewGuid();
        var stored = _vault.Protect(project, "openai", Key);

        _vault.TryUnprotect(Guid.NewGuid(), "openai", stored, out var other).ShouldBeFalse();
        other.ShouldBeEmpty();
        _vault.TryUnprotect(project, "anthropic", stored, out _).ShouldBeFalse();
    }

    [Fact]
    public void AnAlteredCiphertext_DoesNotDecrypt()
    {
        var project = Guid.NewGuid();
        var stored = _vault.Protect(project, "anthropic", Key);
        var altered = stored[..^2] + (stored[^2] == 'A' ? 'B' : 'A') + stored[^1];

        _vault.TryUnprotect(project, "anthropic", altered, out _).ShouldBeFalse();
    }
}
