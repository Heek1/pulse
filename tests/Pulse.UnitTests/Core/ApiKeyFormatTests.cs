using System.Text;
using Pulse.Core.ApiKeys;

namespace Pulse.UnitTests.Core;

public sealed class ApiKeyFormatTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("f", "my")]
    [InlineData("fo", "mzxq")]
    [InlineData("foo", "mzxw6")]
    [InlineData("foob", "mzxw6yq")]
    [InlineData("fooba", "mzxw6ytb")]
    [InlineData("foobar", "mzxw6ytboi")]
    public void Base32_MatchesTheRfc4648TestVectors(string input, string expected) =>
        Base32.Encode(Encoding.ASCII.GetBytes(input)).ShouldBe(expected);

    [Fact]
    public void Generate_ProducesKeysInTheDocumentedShape()
    {
        var key = ApiKeyFormat.Generate().ToKey();

        key.Length.ShouldBe(ApiKeyFormat.KeyLength);
        key.ShouldMatch("^pk_[a-z2-7]{10}_[a-z2-7]{52}$");
    }

    [Fact]
    public void Generate_NeverRepeats()
    {
        var keys = Enumerable.Range(0, 1000).Select(_ => ApiKeyFormat.Generate().ToKey()).ToHashSet(StringComparer.Ordinal);

        keys.Count.ShouldBe(1000);
    }

    [Fact]
    public void TryParse_RoundTripsAGeneratedKey()
    {
        var parts = ApiKeyFormat.Generate();

        ApiKeyFormat.TryParse(parts.ToKey(), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(parts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pk_")]
    [InlineData("sk_abcdefghij_abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxyz")]
    [InlineData("pk-abcdefghij_abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxyz")]
    [InlineData("pk_abcdefghij-abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxyz")]
    [InlineData("pk_ABCDEFGHIJ_abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxyz")]
    [InlineData("pk_abcdefghi1_abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxyz")]
    [InlineData("pk_abcdefghij_abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxy")]
    [InlineData(" pk_abcdefghij_abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxy")]
    [InlineData("pk_abcdefghij_abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwxyza")]
    public void TryParse_RejectsAnythingThatIsNotAWellFormedKey(string? key) =>
        ApiKeyFormat.TryParse(key, out _).ShouldBeFalse();

    [Fact]
    public void ToString_NeverRevealsTheSecret()
    {
        var parts = ApiKeyFormat.Generate();

        parts.ToString().ShouldNotContain(parts.Secret);
        parts.ToString().ShouldContain(parts.Prefix);
    }
}
