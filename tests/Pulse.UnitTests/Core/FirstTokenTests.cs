using System.Text.Json;
using Pulse.Core.Metrics;

namespace Pulse.UnitTests.Core;

public sealed class FirstTokenTests
{
    [Theory]
    [InlineData("""{"pulse.time_to_first_token_ms": 412.5}""", 412.5)]
    [InlineData("""{"gen_ai.response.time_to_first_chunk": 0.35}""", 350)]
    [InlineData("""{"gen_ai.client.operation.time_to_first_chunk": 1}""", 1000)]
    [InlineData("""{"ai.response.msToFirstChunk": 250}""", 250)]
    [InlineData("""{"ai.response.msToFirstChunk": 250, "pulse.time_to_first_token_ms": 0}""", 0)]
    public void IsReadFromTheSdksAndOpenTelemetrysNames_InMilliseconds(string attributes, double expected) =>
        Read(attributes, durationMs: 2000).ShouldNotBeNull().ShouldBe(expected, tolerance: 1e-9);

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"pulse.time_to_first_token_ms": "412"}""")]
    [InlineData("""{"pulse.time_to_first_token_ms": null}""")]
    [InlineData("""{"pulse.time_to_first_token_ms": -1}""")]
    [InlineData("""{"pulse.time_to_first_token_ms": 1e300}""")]
    [InlineData("""{"pulse.time_to_first_token_ms": 2002}""")] // longer than the call
    public void AValueThatCannotBeRight_IsLeftOut(string attributes) => Read(attributes, durationMs: 2000).ShouldBeNull();

    [Fact]
    public void WithoutAttributes_ThereIsNone() => FirstToken.From(null, 2000).ShouldBeNull();

    [Fact]
    public void RoundedPastTheEnd_ItIsTheWholeCall() =>
        Read("""{"pulse.time_to_first_token_ms": 100.1}""", durationMs: 100.04).ShouldBe(100.04);

    private static double? Read(string attributes, double durationMs)
    {
        using var json = JsonDocument.Parse(attributes);
        return FirstToken.From(json.RootElement.Clone(), durationMs);
    }
}
