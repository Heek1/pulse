using Pulse.Core.Ingest;

namespace Pulse.UnitTests.Core;

public sealed class TraceIdsTests
{
    [Theory]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736")]
    [InlineData("4BF92F3577B34DA6A3CE929D0E0E4736")]
    public void TraceId_ParsesW3cHexAndFormatsLowercase(string hex)
    {
        TraceIds.TryParseTraceId(hex, out var traceId).ShouldBeTrue();
        TraceIds.FormatTraceId(traceId).ShouldBe("4bf92f3577b34da6a3ce929d0e0e4736");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e473")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e47366")]
    [InlineData("4bf92f35-77b3-4da6-a3ce-929d0e0e4736")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e473g")]
    public void TraceId_RejectsInvalidValues(string? hex) => TraceIds.TryParseTraceId(hex, out _).ShouldBeFalse();

    [Theory]
    [InlineData("00f067aa0ba902b7")]
    [InlineData("ffffffffffffffff")]
    [InlineData("8000000000000000")]
    public void SpanId_RoundTripsIncludingTheHighBit(string hex)
    {
        TraceIds.TryParseSpanId(hex, out var spanId).ShouldBeTrue();
        TraceIds.FormatSpanId(spanId).ShouldBe(hex);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0000000000000000")]
    [InlineData("00f067aa0ba902b")]
    [InlineData("+0f067aa0ba902b7")]
    [InlineData("00f067aa0ba902bz")]
    public void SpanId_RejectsInvalidValues(string? hex) => TraceIds.TryParseSpanId(hex, out _).ShouldBeFalse();
}
