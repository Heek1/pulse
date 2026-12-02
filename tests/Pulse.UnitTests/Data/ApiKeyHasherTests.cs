using Pulse.Data.ApiKeys;

namespace Pulse.UnitTests.Data;

public sealed class ApiKeyHasherTests
{
    // Cheap parameters keep the suite fast; the defaults are asserted separately.
    private static readonly ApiKeyHasher Cheap = new(new Argon2Parameters(1024, 1, 1));

    [Fact]
    public async Task Hash_WithDefaults_RecordsTheOwaspBaselineInPhcFormat()
    {
        var phc = await new ApiKeyHasher().HashAsync("secret");

        phc.ShouldStartWith("$argon2id$v=19$m=19456,t=2,p=1$");
        phc.Split('$').Length.ShouldBe(6);
    }

    [Fact]
    public async Task Verify_AcceptsOnlyTheOriginalSecret()
    {
        var phc = await Cheap.HashAsync("correct horse battery staple");

        (await ApiKeyHasher.VerifyAsync("correct horse battery staple", phc)).ShouldBeTrue();
        (await ApiKeyHasher.VerifyAsync("correct horse battery stapler", phc)).ShouldBeFalse();
        (await ApiKeyHasher.VerifyAsync(string.Empty, phc)).ShouldBeFalse();
    }

    [Fact]
    public async Task Hash_UsesAFreshSaltEveryTime()
    {
        var first = await Cheap.HashAsync("same");
        var second = await Cheap.HashAsync("same");

        first.ShouldNotBe(second);
    }

    [Fact]
    public async Task Verify_UsesTheParametersStoredInTheHash()
    {
        var phc = await new ApiKeyHasher(new Argon2Parameters(2048, 3, 2)).HashAsync("secret");

        phc.ShouldContain("$m=2048,t=3,p=2$");
        (await ApiKeyHasher.VerifyAsync("secret", phc)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a hash")]
    [InlineData("$argon2i$v=19$m=1024,t=1,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=16$m=1024,t=1,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=999999999,t=1,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=1024,t=500,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=1024,t=1,p=1,x=4$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=1024,t=1,p=1$!!!$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=1024,t=1,p=1$c2FsdHNhbHQ$c2hvcnQ")]
    public async Task Verify_NeverMatchesMalformedOrOutOfBoundsHashes(string phc) =>
        (await ApiKeyHasher.VerifyAsync("secret", phc)).ShouldBeFalse();

    [Theory]
    [InlineData(4, 1, 1)]
    [InlineData(1024, 0, 1)]
    [InlineData(1024, 1, 0)]
    [InlineData(1_000_000, 1, 1)]
    public void Constructor_RejectsOutOfBoundsParameters(int memory, int iterations, int parallelism) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new ApiKeyHasher(new Argon2Parameters(memory, iterations, parallelism)));
}
