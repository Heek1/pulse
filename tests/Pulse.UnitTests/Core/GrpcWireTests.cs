using Pulse.Core.Otlp;

namespace Pulse.UnitTests.Core;

public sealed class GrpcWireTests
{
    [Theory]
    [InlineData("application/grpc", true)]
    [InlineData("application/grpc+proto", true)]
    [InlineData("Application/GRPC; charset=utf-8", true)]
    [InlineData("application/grpc+json", false)]
    [InlineData("application/x-protobuf", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsGrpc_AcceptsProtobufMessagesOnly(string? contentType, bool expected) =>
        GrpcWire.IsGrpc(contentType).ShouldBe(expected);

    [Fact]
    public void Frame_PrefixesTheLength_BigEndian()
    {
        var frame = GrpcWire.Frame([7, 8, 9]);

        frame.ShouldBe(new byte[] { 0, 0, 0, 0, 3, 7, 8, 9 });
        GrpcWire.ReadPrefix(frame).ShouldBe((false, 3u));
    }

    [Fact]
    public void Frame_OfAnEmptyMessage_IsJustThePrefix() => GrpcWire.Frame([]).ShouldBe(new byte[5]);

    [Fact]
    public void ReadPrefix_ReadsTheCompressedFlag() =>
        GrpcWire.ReadPrefix(new byte[] { 1, 0, 1, 0, 0 }).ShouldBe((true, 65_536u));

    [Fact]
    public void ReadPrefix_RefusesAnUnknownFlag_AndAShortPrefix()
    {
        Should.Throw<OtlpFormatException>(() => GrpcWire.ReadPrefix(new byte[] { 2, 0, 0, 0, 0 }));
        Should.Throw<OtlpFormatException>(() => GrpcWire.ReadPrefix(new byte[] { 0, 0, 0 }));
    }

    [Fact]
    public void PercentEncode_KeepsPrintableAscii_AndEncodesTheRest() =>
        GrpcWire.PercentEncode("50% done\nü").ShouldBe("50%25 done%0A%C3%BC");

    [Fact]
    public void StatusDetails_IsAStatusWithRetryInfo_InUnpaddedBase64()
    {
        var encoded = GrpcWire.StatusDetails(GrpcWire.Unavailable, "catching up", TimeSpan.FromSeconds(4.2));

        encoded.ShouldNotEndWith("=");
        var status = new ProtoReader(Unpadded(encoded));
        ReadField(ref status).ShouldBe(1);
        status.ReadVarint().ShouldBe(14UL);
        ReadField(ref status).ShouldBe(2);
        status.ReadString().ShouldBe("catching up");
        ReadField(ref status).ShouldBe(3);
        var any = new ProtoReader(status.ReadBytes());
        status.TryReadTag(out _, out _).ShouldBeFalse();

        ReadField(ref any).ShouldBe(1);
        any.ReadString().ShouldBe("type.googleapis.com/google.rpc.RetryInfo");
        ReadField(ref any).ShouldBe(2);
        var retryInfo = new ProtoReader(any.ReadBytes());
        ReadField(ref retryInfo).ShouldBe(1);
        var duration = new ProtoReader(retryInfo.ReadBytes());
        ReadField(ref duration).ShouldBe(1);
        duration.ReadVarint().ShouldBe(5UL); // rounded up to whole seconds
    }

    [Fact]
    public void StatusDetails_AsksForAtLeastOneSecond() =>
        // RetryInfo { retry_delay: Duration { seconds: 1 } } closes the message.
        Unpadded(GrpcWire.StatusDetails(GrpcWire.ResourceExhausted, "slow down", TimeSpan.Zero))[^4..]
            .ShouldBe(new byte[] { 0x0A, 0x02, 0x08, 0x01 });

    private static byte[] Unpadded(string base64) =>
        Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));

    private static int ReadField(ref ProtoReader reader)
    {
        reader.TryReadTag(out var field, out _).ShouldBeTrue();
        return field;
    }
}
