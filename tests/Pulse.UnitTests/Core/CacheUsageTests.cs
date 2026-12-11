using System.Text.Json;
using Pulse.Core.Pricing;

namespace Pulse.UnitTests.Core;

public sealed class CacheUsageTests
{
    private static JsonElement Attributes(string json) => JsonElement.Parse(json);

    [Fact]
    public void From_ReadsTheOpenTelemetryNames()
    {
        var usage = CacheUsage.From(
            Attributes("""
                {
                  "gen_ai.usage.cache_read.input_tokens": 8000,
                  "gen_ai.usage.cache_creation.input_tokens": 1500,
                  "pulse.usage.cache_creation.long_input_tokens": 500
                }
                """),
            10_000);

        usage.ShouldBe(new CacheUsage(8_000, 1_500, 500));
        usage.IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public void From_ReadsTheAnthropicInstrumentationNames()
    {
        var usage = CacheUsage.From(
            Attributes("""
                {
                  "gen_ai.usage.cache_write.input_tokens": 1500,
                  "anthropic.usage.cache_creation.ephemeral_1h_input_tokens": 1500
                }
                """),
            2_000);

        usage.ShouldBe(new CacheUsage(0, 1_500, 1_500));
    }

    [Fact]
    public void From_IgnoresTheNamesOfSdk01_WhoseInputLeftThemOut()
    {
        CacheUsage.From(Attributes("""{ "pulse.usage.cache_read_tokens": 900, "pulse.usage.cache_write_tokens": 100 }"""), 50)
            .IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void From_CapsEachCountAtWhatIsLeftOfTheInput()
    {
        var usage = CacheUsage.From(
            Attributes("""
                {
                  "gen_ai.usage.cache_read.input_tokens": 700,
                  "gen_ai.usage.cache_creation.input_tokens": 700,
                  "pulse.usage.cache_creation.long_input_tokens": 700
                }
                """),
            1_000);

        usage.ShouldBe(new CacheUsage(700, 300, 300));
    }

    [Theory]
    [InlineData("""{ "gen_ai.usage.cache_read.input_tokens": "800" }""")]
    [InlineData("""{ "gen_ai.usage.cache_read.input_tokens": -1 }""")]
    [InlineData("""{ "gen_ai.usage.cache_read.input_tokens": 1.5 }""")]
    [InlineData("""{ "gen_ai.usage.cache_read.input_tokens": 10000001 }""")]
    [InlineData("""{ "gen_ai.usage.cache_read.input_tokens": null }""")]
    [InlineData("""{ "other": 1 }""")]
    [InlineData("""[ 1, 2 ]""")]
    public void From_IgnoresCountsThatAreNotWholeNumbersInRange(string attributes) =>
        CacheUsage.From(Attributes(attributes), 1_000).IsEmpty.ShouldBeTrue();

    [Fact]
    public void From_IsEmptyWithoutInputTokensOrAttributes()
    {
        var attributes = Attributes("""{ "gen_ai.usage.cache_read.input_tokens": 10 }""");

        CacheUsage.From(attributes, null).IsEmpty.ShouldBeTrue();
        CacheUsage.From(attributes, 0).IsEmpty.ShouldBeTrue();
        CacheUsage.From(null, 1_000).IsEmpty.ShouldBeTrue();
    }
}
