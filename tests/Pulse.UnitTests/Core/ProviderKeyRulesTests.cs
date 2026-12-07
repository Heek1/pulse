using Pulse.Core.Replay;

namespace Pulse.UnitTests.Core;

public sealed class ProviderKeyRulesTests
{
    /// <summary>A key-shaped value built at run time, so no literal in the source looks like a secret.</summary>
    private static string Key(int length, char filler = 'x') => "test-" + new string(filler, length - 5);

    [Theory]
    [InlineData(20)]
    [InlineData(164)]
    [InlineData(512)]
    public void Problem_AcceptsPrintableKeysOfTheAllowedLength(int length) =>
        ProviderKeyRules.Problem(Key(length)).ShouldBeNull();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Problem_RequiresAKey(string? key) =>
        ProviderKeyRules.Problem(key).ShouldBe("A key is required.");

    [Theory]
    [InlineData(19)]
    [InlineData(513)]
    public void Problem_RefusesKeysOfAnotherLength(int length) =>
        ProviderKeyRules.Problem(Key(length)).ShouldBe("A provider key is 20 to 512 characters.");

    [Theory]
    [InlineData(' ')]
    [InlineData('\n')]
    [InlineData('\t')]
    [InlineData('é')]
    [InlineData('\u007f')]
    public void Problem_RefusesSpacesAndCharactersOutsidePrintableAscii(char c) =>
        ProviderKeyRules.Problem(Key(30) + c).ShouldNotBeNull();

    [Fact]
    public void Hint_IsTheLastFourCharacters() =>
        ProviderKeyRules.Hint(Key(30) + "a1B2").ShouldBe("a1B2");

    [Theory]
    [InlineData("openai", true)]
    [InlineData("anthropic", true)]
    [InlineData("OpenAI", false)]
    [InlineData("google", false)]
    [InlineData(null, false)]
    public void Providers_AreTheTwoReplayCalls(string? provider, bool known) =>
        ReplayProviders.IsKnown(provider).ShouldBe(known);
}
